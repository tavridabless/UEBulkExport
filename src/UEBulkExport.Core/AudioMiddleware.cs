using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CUE4Parse.FileProvider.Objects;

namespace UEBulkExport;

public sealed partial class BulkExporter
{
    private readonly SemaphoreSlim _audioContainerSlots = new(2, 2);
    private HashSet<string>? _selectedCriFiles;

    private static string AudioInputIdentity(GameFile file) =>
        file is OsGameFile local ? local.ActualFile.FullName : file.Path;

    private async Task<WorkResult> ExportAudioContainerAsync(GameFile file, string directory,
        string extension, CancellationToken ct)
    {
        await _audioContainerSlots.WaitAsync(ct);
        try { return await ExportAudioContainerCoreAsync(file, directory, extension, ct); }
        finally { _audioContainerSlots.Release(); }
    }

    private async Task<WorkResult> ExportAudioContainerCoreAsync(GameFile file, string directory,
        string extension, CancellationToken ct)
    {
        var video = AudioInputs.IsVideo(extension);
        var looseVideo = video && file is OsGameFile local ? local.ActualFile.FullName : null;
        var data = looseVideo is null ? file.Read() : [];
        var outputs = new List<string>();
        if (!_options.AudioOnly && _options.WriteRawMisc)
        {
            var original = OutputPath(file.Path);
            if (looseVideo is null) WriteBytes(original, data);
            else
            {
                CopyAudioFile(looseVideo, original);
                Interlocked.Increment(ref _written);
            }
            outputs.Add(original);
        }

        if (AudioInputs.IsWwiseBank(extension))
        {
            try
            {
                var bank = ReadWwiseBank(file, data);
                var result = await ExportWwiseBankTracksAsync(bank, file, directory, null, ct);
                return new WorkResult(result.Wrote || outputs.Count > 0, result.HadErrors,
                    [.. outputs, .. result.Outputs ?? []]);
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                return FailedContainer($"Could not read the Wwise bank: {error.Message}");
            }
        }

        using var staged = new StagedAudioInput();
        var decoderFile = file;
        var decoderData = data;
        GameFile? cueSheet = null;
        CriAudioBank? criBank = null;
        CriHcaKey? criKey = null;
        try
        {
            if (extension == "acb" && CriAudioBank.TryGetEmbeddedAwb(data, out var embedded))
            {
                if (embedded.IsEmpty)
                {
                    var external = FindAudioCompanion(file, ".awb") ?? FindAudioCompanion(file, "_streamfiles.awb");
                    if (external is null) return FailedContainer("The CRI cue sheet references a missing companion AWB.");
                    if (_selectedCriFiles?.Contains(AudioInputIdentity(external)) == true)
                        return new WorkResult(outputs.Count > 0, false, outputs);
                    cueSheet = file;
                    decoderFile = external;
                    decoderData = external.Read();
                    criBank = CriAudioBank.OpenAwb(decoderData);
                }
                else criBank = CriAudioBank.OpenAwb(embedded);
            }
            else if (extension == "awb")
            {
                criBank = CriAudioBank.OpenAwb(data);
                cueSheet = FindAudioCompanion(file, ".acb");
                if (cueSheet is null && Path.GetFileNameWithoutExtension(file.Path)
                        .EndsWith("_streamfiles", StringComparison.OrdinalIgnoreCase))
                    cueSheet = FindAudioCompanion(file, ".acb", "_streamfiles".Length);
            }
            if (extension is "acb" or "awb" or "hca")
                criKey = FindCriHcaKey(decoderFile, cueSheet);
        }
        catch (Exception error) when (error is UserFacingException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return FailedContainer(error.Message);
        }

        var inputPath = looseVideo ?? staged.Add(Path.GetFileName(decoderFile.Path), decoderData);
        if (cueSheet is not null)
            staged.Add(Path.GetFileName(cueSheet.Path), cueSheet == file ? data : cueSheet.Read());
        if (criKey is { } suppliedKey)
            staged.AddHcaKey(suppliedKey.ToDecoderSidecar());

        var tracks = video ? await ProbeVideoAsync(inputPath, ct) : await ProbeVgmStreamAsync(inputPath, ct);
        if (tracks is null && video)
        {
            // Older installations sometimes carry FFmpeg by itself. Bink/CRI containers
            // can also have subsongs that only vgmstream recognizes.
            tracks = await ProbeVgmStreamAsync(inputPath, ct);
            if (tracks is null) tracks = [new AudioContainerTrack(null, 0, null, extension)];
        }
        if (tracks is null)
            return FailedContainer("vgmstream could not enumerate this bank. Check the decoder, companion files and codec support.");

        var hadErrors = false;
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            var number = track.Subsong ?? track.AudioStreamIndex + 1;
            var name = string.IsNullOrWhiteSpace(track.Name) ? $"Track_{number:D4}" : $"{number:D4}_{SafeName(track.Name)}";
            var stem = Path.Combine(directory, name);
            var destination = OutputPath($"{stem}.{PortableAudioExtension}");
            var metadata = new AudioSourceMetadata(file.Path, track.Name, extension, name, CodecName: track.Codec);
            var hcaError = criBank is not null
                ? number > criBank.Tracks.Count ? "The CRI decoder returned a track outside the AWB table."
                    : CriHca.Validate(criBank.Tracks[number - 1], criKey, criBank.Subkey, ct)
                : extension == "hca" ? CriHca.Validate(data, criKey, 0, ct) : null;
            if (hcaError is not null)
            {
                hadErrors = true;
                ReportAudioFailure(file, name, hcaError);
                continue;
            }
            var status = await _audio.Value.TryConvertPortableAsync(decoderData, destination, _options.AudioFormat,
                metadata, ct, inputPath, track.Subsong, track.AudioStreamIndex);
            if (status == AudioConversionStatus.Converted)
            {
                Interlocked.Increment(ref _written);
                outputs.Add(destination);
            }
            else
            {
                hadErrors = true;
                ReportAudioFailure(file, name, $"Could not decode {track.Codec} track {number} from this container.");
            }
        }

        if (hadErrors)
            outputs.AddRange(DumpFailedAudioRaw(Path.Combine(directory, "Source"), data,
                new AudioSourceMetadata(file.Path, null, extension), AudioRouting.Detect(extension, data),
                "One or more tracks could not be decoded. See errors.csv for track identifiers.", looseVideo));
        return new WorkResult(outputs.Count > 0, hadErrors, outputs);

        WorkResult FailedContainer(string reason)
        {
            ReportAudioFailure(file, null, reason);
            outputs.AddRange(DumpFailedAudioRaw(Path.Combine(directory, "Source"), data,
                new AudioSourceMetadata(file.Path, null, extension), AudioRouting.Detect(extension, data), reason, looseVideo));
            return new WorkResult(outputs.Count > 0, true, outputs);
        }
    }

    private CriHcaKey? FindCriHcaKey(GameFile audio, GameFile? cueSheet)
    {
        if (_options.CriHcaKeyPath is { } explicitKey) return CriHcaKeyFile.Read(explicitKey);
        // vgmstream looks for a name based on the HCA stream's virtual extension, then .hcakey.
        var sidecar = FindAudioCompanion(audio, ".hcakey") ??
            (cueSheet is null ? null : FindAudioCompanion(cueSheet, ".hcakey")) ??
            FindSiblingAudioFile(audio, ".hcakey");
        if (sidecar is null) return null;
        if (sidecar.Size > CriHcaKeyFile.MaxBytes) throw new UserFacingException("The CRI HCA key file is too large.");
        return CriHcaKeyFile.Parse(sidecar.Read());
    }

    private GameFile? FindAudioCompanion(GameFile source, string suffix, int trimStem = 0) =>
        FindSiblingAudioFile(source, Path.GetFileNameWithoutExtension(source.Path)[..^(trimStem)] + suffix);

    private GameFile? FindSiblingAudioFile(GameFile source, string fileName)
    {
        if (source is OsGameFile osFile)
        {
            var local = Path.Combine(osFile.ActualFile.DirectoryName!, fileName);
            if (File.Exists(local))
                return new OsGameFile(new FileInfo(local), new(_options.Game, _options.Platform));
        }
        var path = Path.Combine(Path.GetDirectoryName(source.Path) ?? "", fileName).Replace('\\', '/');
        return _provider.Files.TryGetValue(path, out var companion) ? companion : null;
    }

    private async Task<IReadOnlyList<AudioContainerTrack>?> ProbeVideoAsync(string input, CancellationToken ct)
    {
        if (_audio.Value.FfmpegPath is not { } ffmpeg) return null;
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!,
            OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        using var result = await ReadAudioProbeAsync(ffprobe,
            ["-v", "error", "-protocol_whitelist", "file", "-select_streams", "a", "-show_entries",
                "stream=codec_name:stream_tags=title,language", "-of", "json", input], ct);
        if (result is null || !result.RootElement.TryGetProperty("streams", out var streams) ||
            streams.ValueKind != JsonValueKind.Array) return null;
        return streams.EnumerateArray().Select((stream, index) =>
        {
            var codec = AudioProbeString(stream, "codec_name") ?? "video audio";
            var title = stream.TryGetProperty("tags", out var tags)
                ? AudioProbeString(tags, "title") ?? AudioProbeString(tags, "language")
                : null;
            return new AudioContainerTrack(null, index, title, codec);
        }).ToArray();
    }

    private async Task<IReadOnlyList<AudioContainerTrack>?> ProbeVgmStreamAsync(string input, CancellationToken ct)
    {
        if (_audio.Value.VgmStreamPath is not { } vgmstream) return null;
        using var first = await ReadAudioProbeAsync(vgmstream, ["-m", "-I", "-i", input], ct);
        if (first is null) return null;
        var hasStreamInfo = first.RootElement.TryGetProperty("streamInfo", out var info);
        var count = hasStreamInfo && info.TryGetProperty("total", out var total) && total.TryGetInt32(out var value)
            ? Math.Max(1, value) : 1;
        if (count > 100_000) throw new InvalidDataException($"Invalid vgmstream subsong count: {count}.");
        var tracks = new List<AudioContainerTrack>(count) { FromVgmStream(first.RootElement, 1) };
        for (var index = 2; index <= count; index++)
        {
            using var metadata = await ReadAudioProbeAsync(vgmstream,
                ["-m", "-I", "-i", "-s", index.ToString(CultureInfo.InvariantCulture), input], ct);
            tracks.Add(metadata is null ? new AudioContainerTrack(index, 0, null, "bank audio")
                : FromVgmStream(metadata.RootElement, index));
        }
        return tracks;
    }

    private static AudioContainerTrack FromVgmStream(JsonElement root, int index) =>
        new(index, 0, root.TryGetProperty("streamInfo", out var info) ? AudioProbeString(info, "name") : null,
            AudioProbeString(root, "encoding") ?? "bank audio");

    private static string? AudioProbeString(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<JsonDocument?> ReadAudioProbeAsync(string executable, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (!process.Start()) return null;
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, stderr, process.WaitForExitAsync(timeout.Token));
            return process.ExitCode == 0 && output.Result.Length > 0 ? JsonDocument.Parse(output.Result) : null;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception error) when (error is IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private sealed record AudioContainerTrack(int? Subsong, int AudioStreamIndex, string? Name, string Codec);

    private sealed class StagedAudioInput : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ueb-audio-");
        private readonly List<string> _files = [];

        public string Add(string fileName, byte[] bytes)
        {
            var path = Path.Combine(_directory.FullName, SafeName(Path.GetFileNameWithoutExtension(fileName)) +
                Path.GetExtension(fileName));
            _files.Add(path);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void AddHcaKey(byte[] bytes)
        {
            var path = Path.Combine(_directory.FullName, ".hcakey");
            _files.Add(path);
            File.WriteAllBytes(path, bytes);
        }

        public void Dispose()
        {
            foreach (var file in _files) AtomicFile.TryDelete(file);
            try { _directory.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
