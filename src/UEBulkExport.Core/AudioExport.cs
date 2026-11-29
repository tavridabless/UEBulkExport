using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.Sound.Node;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion.Sounds;

namespace UEBulkExport;

internal sealed record BlueprintAudioExport(AudioFormat Format, string Directory, string? ErrorReport,
    int Files, int FailedEntries, int FailedObjects, int LockedContainers)
{
    public bool HasGaps => FailedEntries > 0 || FailedObjects > 0 || LockedContainers > 0;
}

public sealed partial class BulkExporter
{
    private bool WantsPortableAudio => _options.ConvertAudio && _options.AudioFormat is AudioFormat.Ogg or AudioFormat.Mp3;
    private string PortableAudioExtension => _options.AudioFormat.ToString().ToLowerInvariant();

    private static bool IsSoundExport(UObject export) => export is USoundWave or USoundNodeWave or UAkMediaAssetData;

    private static bool IsLooseAudio(GameFile file) => AudioInputs.Matches(file.Extension);

    internal async Task<BlueprintAudioExport> ExportBlueprintAudioAsync(Options source, string workspace,
        CancellationToken ct)
    {
        var output = Path.Combine(workspace, "Audio");
        var options = new Options
        {
            PaksDirectory = _options.PaksDirectory,
            OutputDirectory = output,
            UsmapPath = _options.UsmapPath,
            Game = _options.Game,
            Platform = _options.Platform,
            VgmStreamPath = source.VgmStreamPath,
            FFmpegPath = source.FFmpegPath,
            CriHcaKeyPath = source.CriHcaKeyPath,
            RadAudioDecoderPath = source.RadAudioDecoderPath,
            AudioFormat = source.AudioFormat,
            DumpFailedAudioRaw = source.DumpFailedAudioRaw,
            AudioOnly = true,
            Mode = ExportMode.Full,
            WriteJson = false,
            WriteRawMisc = false,
            Threads = Math.Clamp(source.Threads, 1, 4),
            Verbose = source.Verbose
        };
        using var audioExporter = new BulkExporter(options, _provider);
        var files = audioExporter.SelectFiles(ct, allowEmpty: true, predicate: file => file.IsUePackage || IsLooseAudio(file));
        var summary = await audioExporter.RunAsync(files, ct);

        var errors = Path.Combine(output, "errors.csv");
        var produced = Directory.EnumerateFiles(output, $"*.{audioExporter.PortableAudioExtension}",
            SearchOption.AllDirectories).Count();
        return new BlueprintAudioExport(source.AudioFormat, Path.GetRelativePath(workspace, output),
            File.Exists(errors) ? Path.GetRelativePath(workspace, errors) : null, produced,
            summary.FailedEntries, summary.FailedObjects, Containers.Count(container => container.IsLocked));
    }

    private async Task<WorkResult> ExportAudioPackageAsync(GameFile file, CancellationToken ct)
    {
        var package = _provider.LoadPackage(file);
        if (!package.IsFullyLoaded)
            throw new IOException("CUE4Parse could not load the package export table.");

        var sounds = new List<UObject>();
        var hadErrors = false;
        for (var index = 0; index < package.ExportMapLength; index++)
        {
            ct.ThrowIfCancellationRequested();
            var export = package.ResolvePackageIndex(new FPackageIndex(package, index + 1));
            var className = export?.Class?.Name.Text;
            if (className is null || !(IsSoundClass(className) || WantsPortableAudio && IsWwiseEventClass(className))) continue;
            var name = export!.Name.Text;
            try
            {
                if (export.Load<UObject>() is { } sound &&
                    (IsSoundExport(sound) || WantsPortableAudio && sound is UAkAudioEvent or UAkAudioEventData))
                    sounds.Add(sound);
                else
                {
                    hadErrors = true;
                    ReportAudioFailure(file, name, $"CUE4Parse could not load this {className} audio export.");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                hadErrors = true;
                Interlocked.Increment(ref _failedObjects);
                RecordError($"{file.Path} :: {name}", error, file.Path);
            }
        }
        var result = await ExportSoundsAsync(sounds, file, ct);
        return result with { HadErrors = hadErrors || result.HadErrors };
    }

    private static bool IsSoundClass(string name) =>
        name is "SoundNodeWave" || name.StartsWith("SoundWave", StringComparison.Ordinal) ||
        name.StartsWith("AkMediaAsset", StringComparison.Ordinal);

    private async Task<WorkResult> ExportSoundsAsync(IEnumerable<UObject> exports, GameFile file, CancellationToken ct)
    {
        var outputRoot = Path.GetFullPath(_options.OutputDirectory);
        var packagePath = Path.GetRelativePath(outputRoot, OutputPath(file.Path));
        var directory = WantsPortableAudio ? packagePath + ".audio" : Path.GetDirectoryName(packagePath)!;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wrote = false;
        var hadErrors = false;
        var outputs = new List<string>();

        foreach (var export in exports.Where(IsSoundExport))
        {
            ct.ThrowIfCancellationRequested();
            var name = SafeName(export.Name);
            if (WantsPortableAudio)
            {
                var unique = name;
                for (var suffix = 2; !usedNames.Add(unique); suffix++) unique = $"{name}_{suffix}";
                name = unique;
            }

            try
            {
                SoundDecoder.Decode(export, !WantsPortableAudio, out var format, out var data);
                if (data is not { Length: > 0 })
                {
                    if (WantsPortableAudio)
                    {
                        hadErrors = true;
                        ReportAudioFailure(file, export.Name, "No audio bytes were available for this asset.");
                    }
                    continue;
                }

                var extension = string.IsNullOrWhiteSpace(format) ? "bin"
                    : SafeName(format.ToLowerInvariant().TrimStart('.'));
                if (extension.Length == 0) extension = "bin";
                var stem = Path.Combine(directory, name);
                if (WantsPortableAudio && RadAudioStream.IsFormat(format) &&
                    export is USoundWave { RunningPlatformData.Chunks: { } chunks })
                {
                    try { data = RadAudioStream.RemoveChunkSeekTables(data, chunks.Select(chunk => chunk.AudioDataSize)); }
                    catch (InvalidDataException error)
                    {
                        hadErrors = true;
                        ReportAudioFailure(file, export.Name, error.Message);
                        var diagnosticFiles = DumpFailedAudioRaw(stem, data,
                            new AudioSourceMetadata(file.Path, null, extension, export.Name),
                            AudioRouting.Detect(extension, data), error.Message);
                        wrote |= diagnosticFiles.Count > 0;
                        outputs.AddRange(diagnosticFiles);
                        continue;
                    }
                }
                var sampleRate = export is USoundWave ? export.GetOrDefault<int>("SampleRate") : 0;
                var channels = export is USoundWave ? export.GetOrDefault<int>("NumChannels") : 0;
                var result = await WriteSoundAsync(file, export.Name, stem, extension, data, ct, sampleRate: sampleRate,
                    channels: channels);
                wrote |= result.Wrote;
                hadErrors |= result.HadErrors;
                outputs.AddRange(result.Outputs ?? []);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                hadErrors = true;
                Interlocked.Increment(ref _failedObjects);
                RecordError($"{file.Path} :: {export.Name}", error, file.Path);
            }
        }
        if (WantsPortableAudio)
        {
            var embedded = await ExportEmbeddedWwiseAsync(exports, file, directory, ct);
            wrote |= embedded.Wrote;
            hadErrors |= embedded.HadErrors;
            outputs.AddRange(embedded.Outputs ?? []);
        }
        return new WorkResult(wrote, hadErrors, outputs);
    }

    private Task<WorkResult> ExportLooseSoundAsync(GameFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var extension = file.Extension.TrimStart('.').ToLowerInvariant();
        var path = Path.GetRelativePath(Path.GetFullPath(_options.OutputDirectory), OutputPath(file.Path));
        var directory = Path.Combine(_options.AudioOnly ? "Loose" : "LooseAudio", path);
        if (AudioInputs.IsWwiseBank(extension) || AudioInputs.IsSubsongBank(extension) ||
            AudioInputs.IsVideo(extension) || extension == "hca")
            return ExportAudioContainerAsync(file, directory, extension, ct);
        if (extension == "wem")
            return ExportLooseWwiseTrackAsync(file, directory, ct);
        if (_options.AudioOnly)
            return WriteSoundAsync(file, null, Path.Combine(directory, "Audio"), extension, file.Read(), ct);

        // Keep the original loose entry at its container path. Distinct inputs such as
        // Tone.wav and Tone.flac get separate converted paths.
        var stem = Path.Combine(directory, "Audio");
        return WriteSoundAsync(file, null, stem, extension, file.Read(), ct,
            originalPath: _options.WriteRawMisc ? OutputPath(path) : null);
    }

    private async Task<WorkResult> WriteSoundAsync(GameFile file, string? objectName, string stem,
        string extension, byte[] data, CancellationToken ct, string? originalPath = null, string? eventName = null,
        int sampleRate = 0, int channels = 0)
    {
        if (WantsPortableAudio)
        {
            var portablePath = OutputPath($"{stem}.{PortableAudioExtension}");
            var mediaId = 0u;
            var wwise = extension.Equals("wem", StringComparison.OrdinalIgnoreCase) &&
                TryWwiseMediaId(objectName, file.Path, out mediaId);
            var metadata = new AudioSourceMetadata(file.Path,
                eventName ?? (wwise ? FindWwiseEvents(mediaId, ct).FirstOrDefault() : null),
                extension, objectName, sampleRate, channels);
            var route = AudioRouting.Detect(extension, data);
            if (_options.AudioFormat == AudioFormat.Ogg && route.Vorbis && AudioRouting.CanCopyVorbis(data))
            {
                var destination = originalPath?.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) == true
                    ? originalPath : portablePath;
                return new WorkResult(WriteBytes(destination, data), false, [destination]);
            }

            // An invalid container should never be mistaken for the selected output on resume.
            extension = SafeName(route.Extension);
            var sourcePath = originalPath ?? OutputPath(extension == PortableAudioExtension
                ? $"{stem}.{extension}.bin" : $"{stem}.{extension}");
            WriteBytes(sourcePath, data);
            var decoderPath = sourcePath.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase) ? sourcePath : null;
            var conversion = wwise
                ? await ConvertWwiseTrackAsync(data, portablePath, metadata, mediaId, ct, decoderPath)
                : await _audio.Value.TryConvertPortableAsync(data, portablePath, _options.AudioFormat, metadata, ct, decoderPath);
            if (conversion == AudioConversionStatus.Converted)
                return ConvertedSound(sourcePath, portablePath);

            var reason = conversion == AudioConversionStatus.Unavailable
                ? "FFmpeg was not found. Set its path to encode the requested audio format."
                : route.Extension == "rada"
                    ? $"Could not convert RAD Audio to {_options.AudioFormat}. Check radadec and FFmpeg."
                    : $"Could not convert {route.Codec} audio to {_options.AudioFormat}. Check FFmpeg and vgmstream.";
            ReportAudioFailure(file, objectName, reason);
            return new WorkResult(true, true, [sourcePath, .. DumpFailedAudioRaw(stem, data, metadata, route, reason)]);
        }

        var original = OutputPath($"{stem}.{extension}");
        WriteBytes(original, data);
        if (!_options.ConvertAudio || extension is "wav" or "ogg" or "bin")
            return new WorkResult(true, false, [original]);

        var wav = OutputPath($"{stem}.wav");
        var result = await _audio.Value.TryConvertToWavAsync(original, wav, ct);
        if (result == AudioConversionStatus.Converted) return ConvertedSound(original, wav);
        if (result == AudioConversionStatus.Failed)
            ReportAudioFailure(file, objectName, "vgmstream did not produce a complete WAV file.");
        return new WorkResult(true, result == AudioConversionStatus.Failed, [original]);
    }

    private WorkResult ConvertedSound(string sourcePath, string outputPath)
    {
        Interlocked.Increment(ref _written);
        if (_options.Verbose) Log.Raw($"  + {outputPath}");
        return new WorkResult(true, false, [sourcePath, outputPath]);
    }

    private void ReportAudioFailure(GameFile file, string? objectName, string reason)
    {
        Interlocked.Increment(ref _failedObjects);
        var label = objectName is null ? file.Path : $"{file.Path} :: {objectName}";
        RecordError(label, new IOException(reason), file.Path);
    }

    private IReadOnlyList<string> DumpFailedAudioRaw(string stem, byte[] data, AudioSourceMetadata metadata,
        AudioRoute route, string reason, string? looseFile = null)
    {
        if (!_options.DumpFailedAudioRaw) return [];
        var path = OutputPath(Path.Combine("AudioFailed", stem + "." + SafeName(route.Extension)));
        var report = path + ".json";
        long count = data.Length;
        var signature = Convert.ToHexString(data.AsSpan(0, Math.Min(data.Length, 32)));
        if (looseFile is null) WriteBytes(path, data);
        else
        {
            CopyAudioFile(looseFile, path);
            Interlocked.Increment(ref _written);
            using var copy = File.OpenRead(path);
            count = copy.Length;
            Span<byte> header = stackalloc byte[(int)Math.Min(count, 32)];
            copy.ReadExactly(header);
            signature = Convert.ToHexString(header);
        }
        AtomicFile.WriteAllBytes(report, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = metadata.SourcePath,
            sourceName = metadata.SourceName,
            sourceEvent = metadata.EventName,
            sourceCodec = metadata.SourceCodec,
            detectedCodec = route.Codec,
            signature,
            bytes = count,
            error = reason
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return [path, report];
    }
}
