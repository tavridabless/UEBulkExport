using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Wwise;

namespace UEBulkExport;

public sealed partial class BulkExporter
{
    private Lazy<IReadOnlyDictionary<uint, string[]>>? _wwiseEvents;
    private readonly ConcurrentDictionary<(uint Id, string Hash), TaskCompletionSource<EncodedWwiseMedia>> _encodedWwise = [];

    private static bool IsWwiseEventClass(string className) =>
        className is "AkAudioEvent" or "AkAudioEventData" or "WwiseEvent" or "WuiEvent";

    private static WwiseReader ReadWwiseBank(GameFile file, byte[] data)
    {
        if (!data.AsSpan().StartsWith("BKHD"u8) && !data.AsSpan().StartsWith("AKPK"u8))
            throw new InvalidDataException("Expected a BKHD bank or AKPK package.");
        if (data.AsSpan().StartsWith("BKHD"u8)) ValidateWwiseBankSections(data);
        using var archive = new FWwiseArchive(file.Path, data, new());
        return new WwiseReader(archive, new WwiseArchiveSource());
    }

    private static void ValidateWwiseBankSections(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < 8)
                throw new InvalidDataException("Wwise section header is truncated.");
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
            if (size < 0 || size > bytes.Length - 8)
                throw new InvalidDataException("Wwise section extends past the end of the bank.");
            bytes = bytes[(8 + size)..];
        }
    }

    private string[] FindWwiseEvents(uint id, CancellationToken ct)
    {
        var existing = Volatile.Read(ref _wwiseEvents);
        if (existing is null)
        {
            var candidate = new Lazy<IReadOnlyDictionary<uint, string[]>>(() => ReadWwiseEvents(ct));
            existing = Interlocked.CompareExchange(ref _wwiseEvents, candidate, null) ?? candidate;
        }
        return existing.Value.TryGetValue(id, out var events) ? events : [];
    }

    private IReadOnlyDictionary<uint, string[]> ReadWwiseEvents(CancellationToken ct)
    {
        var index = new Dictionary<uint, HashSet<string>>();
        var failures = 0;
        foreach (var file in _provider.Files.Values.Where(file => file.IsUePackage)
                     .DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var package = _provider.LoadPackage(file);
                for (var i = 0; i < package.ExportMapLength; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var export = package.ResolvePackageIndex(new FPackageIndex(package, i + 1));
                    if (export?.Class?.Name.Text is not { } name || !IsWwiseEventClass(name)) continue;
                    var obj = export.Load<UObject>();
                    if (obj is UAkAudioEvent audioEvent)
                        foreach (var media in GetWwiseEventMedia(audioEvent))
                            Add(media.MediaId, audioEvent.Name);
                    if (obj is UAkAudioEventData legacy)
                        foreach (var media in legacy.MediaList)
                            if (TryWwiseMediaId(media.Name.Text, "", out var id)) Add(id, legacy.Name);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                failures++;
                if (_options.Verbose) Log.Warn($"Wwise event inspection failed for {file.Path}: {error.Message}");
            }
        }

        if (failures > 0) Log.Warn($"Could not inspect {failures} packages for Wwise event names.");
        return index.ToDictionary(pair => pair.Key, pair => pair.Value.Order(StringComparer.OrdinalIgnoreCase).ToArray());

        void Add(uint id, string name)
        {
            if (id == 0 || string.IsNullOrWhiteSpace(name)) return;
            if (!index.TryGetValue(id, out var names))
                index.Add(id, names = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            names.Add(name);
        }
    }

    private static IEnumerable<FWwiseEventCookedData> GetWwiseEventData(UAkAudioEvent audioEvent) =>
        audioEvent.EventCookedData is { } cooked ? cooked.EventLanguageMap.Values.OfType<FWwiseEventCookedData>() : [];

    private static IEnumerable<FWwiseMediaCookedData> GetWwiseEventMedia(UAkAudioEvent audioEvent) =>
        GetWwiseEventData(audioEvent).SelectMany(item =>
            item.Media.Concat(item.SwitchContainerLeaves.SelectMany(leaf => leaf.Media)));

    private async Task<WorkResult> ExportWwiseBankTracksAsync(WwiseReader bank, GameFile file, string directory,
        string? eventName, CancellationToken ct)
    {
        var outputs = new List<string>();
        var hadErrors = false;
        foreach (var (name, encoded) in bank.WwiseEncodedMedias.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var result = await ExportWwiseTrackAsync(encoded.GetData(), file, directory, name, eventName, ct);
            hadErrors |= result.HadErrors;
            outputs.AddRange(result.Outputs ?? []);
        }
        return new WorkResult(outputs.Count > 0, hadErrors, outputs);
    }

    private async Task<WorkResult> ExportEmbeddedWwiseAsync(IEnumerable<UObject> objects, GameFile file,
        string directory, CancellationToken ct)
    {
        var outputs = new List<string>();
        var hadErrors = false;
        foreach (var audioEvent in objects.OfType<UAkAudioEvent>())
        {
            ct.ThrowIfCancellationRequested();
            var eventDirectory = Path.Combine(directory, "Wwise", SafeName(audioEvent.Name));
            var seen = new HashSet<(uint Id, string Hash)>();
            var writtenMediaIds = new HashSet<uint>();
            foreach (var media in GetWwiseEventMedia(audioEvent))
            {
                if (media.PackagedFile?.BulkData?.WemFile is not { } wem) continue;
                var data = wem.GetData();
                var hash = Convert.ToHexString(SHA256.HashData(data));
                if (!seen.Add((media.MediaId, hash))) continue;
                var name = media.MediaId.ToString(CultureInfo.InvariantCulture);
                var mediaDirectory = writtenMediaIds.Add(media.MediaId) ? eventDirectory
                    : Path.Combine(eventDirectory, hash[..16]);
                var result = await ExportWwiseTrackAsync(data, file, mediaDirectory, name, audioEvent.Name, ct);
                hadErrors |= result.HadErrors;
                outputs.AddRange(result.Outputs ?? []);
            }

            var banks = GetWwiseEventData(audioEvent).SelectMany(item =>
                item.SoundBanks.Concat(item.SwitchContainerLeaves.SelectMany(leaf => leaf.SoundBanks)))
                .Where(item => item.PackagedFile?.BulkData is not null)
                .DistinctBy(item => item.SoundBankId);
            foreach (var item in banks)
            {
                var result = await ExportWwiseBankTracksAsync(item.PackagedFile!.BulkData!, file,
                    Path.Combine(eventDirectory, item.SoundBankId.ToString(CultureInfo.InvariantCulture)), audioEvent.Name, ct);
                hadErrors |= result.HadErrors;
                outputs.AddRange(result.Outputs ?? []);
            }
        }
        return new WorkResult(outputs.Count > 0, hadErrors, outputs);
    }

    private async Task<WorkResult> ExportWwiseTrackAsync(byte[] bytes, GameFile file, string directory,
        string name, string? eventName, CancellationToken ct, string? original = null)
    {
        var events = eventName is not null ? [eventName]
            : TryWwiseMediaId(name, file.Path, out var mediaId) ? FindWwiseEvents(mediaId, ct) : [];
        var prefix = events.Length > 0 ? SafeName(events[0]) + "_" : "";
        var stem = Path.Combine(directory, prefix + SafeName(name));
        var result = await WriteSoundAsync(file, name, stem, "wem", bytes, ct, original, events.FirstOrDefault());
        if (result.HadErrors || events.Length <= 1) return result;

        var encoded = result.Outputs?.FirstOrDefault(path => path.EndsWith("." + PortableAudioExtension,
            StringComparison.OrdinalIgnoreCase));
        if (encoded is null) return result;
        var outputs = new List<string>(result.Outputs!);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { encoded };
        foreach (var alias in events.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            var destination = OutputPath(Path.Combine(directory, $"{SafeName(alias)}_{SafeName(name)}.{PortableAudioExtension}"));
            if (!used.Add(destination)) continue;
            CopyAudioFile(encoded, destination);
            Interlocked.Increment(ref _written);
            outputs.Add(destination);
        }
        return result with { Outputs = outputs };
    }

    private Task<WorkResult> ExportLooseWwiseTrackAsync(GameFile file, string directory, CancellationToken ct) =>
        ExportWwiseTrackAsync(file.Read(), file, directory, Path.GetFileNameWithoutExtension(file.Path),
            null, ct, _options.AudioOnly || !_options.WriteRawMisc ? null : OutputPath(file.Path));

    private static bool TryWwiseMediaId(string? objectName, string filePath, out uint id) =>
        uint.TryParse(objectName, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0 ||
        uint.TryParse(Path.GetFileNameWithoutExtension(filePath), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    private async Task<AudioConversionStatus> ConvertWwiseTrackAsync(ReadOnlyMemory<byte> data,
        string portablePath, AudioSourceMetadata metadata, uint mediaId, CancellationToken ct, string? decoderPath)
    {
        var key = (mediaId, Convert.ToHexString(SHA256.HashData(data.Span)));
        var slot = new TaskCompletionSource<EncodedWwiseMedia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = _encodedWwise.GetOrAdd(key, slot);
        if (shared != slot)
        {
            var existing = await shared.Task.WaitAsync(ct);
            if (existing.Output is { } output)
                CopyAudioFile(output, portablePath);
            return existing.Status;
        }

        var status = AudioConversionStatus.Failed;
        try
        {
            status = await _audio.Value.TryConvertPortableAsync(data, portablePath, _options.AudioFormat, metadata, ct, decoderPath);
            return status;
        }
        finally
        {
            slot.SetResult(new EncodedWwiseMedia(status, status == AudioConversionStatus.Converted ? portablePath : null));
        }
    }

    private static void CopyAudioFile(string source, string output)
    {
        if (source.Equals(output, StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = AtomicFile.CreateTemporaryPath(output);
        try
        {
            File.Copy(source, temporary);
            AtomicFile.Publish(temporary, output);
        }
        finally { AtomicFile.TryDelete(temporary); }
    }

    private sealed record EncodedWwiseMedia(AudioConversionStatus Status, string? Output);
}
