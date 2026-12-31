using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace UEBulkExport;

internal enum AudioConversionStatus { Unavailable, Converted, Failed }

internal sealed class Audio
{
    private readonly string? _ffmpeg;
    private readonly string? _vgmStream;
    private readonly string? _binkDecoder;
    private readonly string? _radDecoder;
    internal string? VgmStreamPath => _vgmStream;
    internal string? FfmpegPath => _ffmpeg;

    public Audio(Options options)
    {
        var searchDirectories = Natives.CandidateDirectories(options).Where(Directory.Exists).ToArray();
        _vgmStream = ResolveExecutable(options.VgmStreamPath, "vgmstream-cli", searchDirectories);
        if (options.AudioFormat != AudioFormat.Wav)
        {
            _ffmpeg = ResolveExecutable(options.FFmpegPath, "ffmpeg", searchDirectories);
            if (OperatingSystem.IsWindows())
            {
                _binkDecoder = ResolveExecutable(null, "binkadec", searchDirectories);
                _radDecoder = ResolveExecutable(options.RadAudioDecoderPath, "radadec", searchDirectories);
            }
        }

        if (_vgmStream is not null)
            Log.Info($"vgmstream: {_vgmStream}");
        else if (options.AudioFormat == AudioFormat.Wav)
            Log.Warn("vgmstream not found - BINKA/ADPCM audio is written in its original form. " +
                     "Pass --vgmstream to also get .wav files.", DiagnosticCategory.Tool);

        if (_ffmpeg is not null)
            Log.Info($"FFmpeg: {_ffmpeg}");
        else if (options.AudioFormat != AudioFormat.Wav)
            Log.Warn("FFmpeg not found. Add it to PATH or set --ffmpeg to encode OGG/MP3 audio.", DiagnosticCategory.Tool);

        if (_radDecoder is not null)
            Log.Info($"RAD Audio decoder: {_radDecoder}");
    }

    internal static string? ResolveExecutable(string? explicitPath, string name, IEnumerable<string> searchDirectories)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return Path.GetFullPath(explicitPath);

        var pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var directory in searchDirectories.Concat(pathDirectories))
        {
            var path = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return null;
    }

    internal Task<AudioConversionStatus> TryConvertToWavAsync(string sourcePath, string wavPath, CancellationToken ct) =>
        ConvertAsync(_vgmStream, "vgmstream", sourcePath, wavPath,
            output => ["-o", output, sourcePath], ct);

    internal async Task<AudioConversionStatus> TryConvertPortableAsync(ReadOnlyMemory<byte> data,
        string destination, AudioFormat format, AudioSourceMetadata metadata, CancellationToken ct,
        string? decoderPath = null, int? subsong = null, int audioStreamIndex = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (data.IsEmpty && decoderPath is null) return AudioConversionStatus.Failed;
        var route = AudioRouting.Detect(metadata.SourceCodec, data.Span);
        if (format == AudioFormat.Ogg && route.Vorbis && AudioRouting.CanCopyVorbis(data.Span))
        {
            await WritePortableAsync(data, destination, ct);
            return AudioConversionStatus.Converted;
        }
        if (_ffmpeg is null) return AudioConversionStatus.Unavailable;

        string? temporarySource = null;
        try
        {
            var vendorDecoder = subsong.HasValue ? null : route.Extension switch
            {
                "binka" => _binkDecoder,
                "rada" => _radDecoder,
                _ => null
            };
            string? diagnostic = route.Extension == "rada" && vendorDecoder is null
                ? "radadec was not found. Add the RAD Audio decoder to PATH or a helper directory."
                : null;
            if (route.Extension == "rada" && vendorDecoder is not null)
            {
                diagnostic = await DecodeVendorAsync(vendorDecoder, await GetDecoderPathAsync());
                if (diagnostic is null) return AudioConversionStatus.Converted;
            }
            if (_vgmStream is not null && (route.PreferVgmstream || subsong.HasValue))
            {
                var decoderFailure = await DecodeAndEncodeAsync(await GetDecoderPathAsync());
                if (decoderFailure is null) return AudioConversionStatus.Converted;
                diagnostic = diagnostic is null ? decoderFailure : $"{diagnostic}; {decoderFailure}";
            }

            if (!subsong.HasValue)
            {
                if (route.Extension == "binka" && vendorDecoder is not null)
                {
                    var vendorFailure = await DecodeVendorAsync(vendorDecoder, await GetDecoderPathAsync());
                    if (vendorFailure is null) return AudioConversionStatus.Converted;
                    diagnostic = diagnostic is null ? vendorFailure : $"{diagnostic}; {vendorFailure}";
                }

                var directFailure = await EncodePortableAsync(data, destination, format, metadata, route, ct,
                    sourcePath: data.IsEmpty ? decoderPath : null, audioStreamIndex: audioStreamIndex);
                if (directFailure is null) return AudioConversionStatus.Converted;
                diagnostic = diagnostic is null ? directFailure : $"{diagnostic}; {directFailure}";

                if (route.AllowSeekableInput && !data.IsEmpty)
                {
                    // Some MP4 files place the sample index after the audio/video data.
                    // Their demuxer must seek back after parsing the index.
                    var seekableFailure = await EncodePortableAsync(data, destination, format, metadata, route, ct,
                        sourcePath: await GetDecoderPathAsync(), audioStreamIndex: audioStreamIndex);
                    if (seekableFailure is null) return AudioConversionStatus.Converted;
                    diagnostic = seekableFailure;
                }

                if (_vgmStream is not null && !route.PreferVgmstream && !route.AllowSeekableInput)
                {
                    var decodedFailure = await DecodeAndEncodeAsync(await GetDecoderPathAsync());
                    if (decodedFailure is null) return AudioConversionStatus.Converted;
                    diagnostic = $"{diagnostic}; {decodedFailure}";
                }
            }

            Log.Warn($"Audio conversion failed on {metadata.SourcePath}: {diagnostic ?? "vgmstream was not found."}");
            return AudioConversionStatus.Failed;
        }
        finally
        {
            if (temporarySource is not null) AtomicFile.TryDelete(temporarySource);
        }

        async Task<string> GetDecoderPathAsync()
        {
            if (decoderPath is not null) return decoderPath;
            var path = Path.Combine(Path.GetTempPath(), $"uebulk-audio-{Guid.NewGuid():N}.{route.Extension}");
            temporarySource = path;
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await stream.WriteAsync(data, ct);
            return decoderPath = path;
        }

        Task<string?> DecodeAndEncodeAsync(string path)
        {
            var decoder = StartInfo(_vgmStream!);
            decoder.ArgumentList.Add("-p");
            decoder.ArgumentList.Add("-i");
            if (subsong is { } index)
            {
                decoder.ArgumentList.Add("-s");
                decoder.ArgumentList.Add(index.ToString(CultureInfo.InvariantCulture));
            }
            decoder.ArgumentList.Add(path);
            return EncodePortableAsync(data, destination, format, metadata, route, ct, decoder: decoder);
        }

        async Task<string?> DecodeVendorAsync(string executable, string path)
        {
            var pipeName = $"UEBulkExport-Audio-{Guid.NewGuid():N}";
            await using var pcm = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var decoder = StartInfo(executable);
            foreach (var argument in new[] { "-i", path, "-o", @"\\.\pipe\" + pipeName })
                decoder.ArgumentList.Add(argument);
            return await EncodePortableAsync(data, destination, format, metadata, route, ct, decoder: decoder,
                decoderName: Path.GetFileNameWithoutExtension(executable), decoderOutput: pcm);
        }
    }

    private async Task<string?> EncodePortableAsync(ReadOnlyMemory<byte> data, string destination, AudioFormat format,
        AudioSourceMetadata metadata, AudioRoute route, CancellationToken ct, ProcessStartInfo? decoder = null,
        string? sourcePath = null, int audioStreamIndex = 0, string decoderName = "vgmstream",
        NamedPipeServerStream? decoderOutput = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = AtomicFile.CreateTemporaryPath(destination);
        var encoder = StartInfo(_ffmpeg!, redirectInput: sourcePath is null);
        List<string> arguments =
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-abort_on", "empty_output",
            "-filter_threads", "1", "-protocol_whitelist", sourcePath is null ? "pipe" : "file"
        ];
        if (decoder is not null) arguments.AddRange(["-f", "wav"]);
        else if (route.Extension == "pcm" && metadata.Channels is >= 1 and <= 32 &&
                 metadata.SampleRate is >= 8000 and <= 384000 && data.Length % (metadata.Channels * 2) == 0)
            arguments.AddRange(["-f", "s16le",
                "-ar", metadata.SampleRate.ToString(CultureInfo.InvariantCulture),
                "-ac", metadata.Channels.ToString(CultureInfo.InvariantCulture)]);
        arguments.AddRange(["-i", sourcePath ?? "pipe:0", "-map", $"0:a:{audioStreamIndex}", "-map_metadata", "-1"]);
        arguments.AddRange(["-metadata", $"source_path={metadata.SourcePath}",
            "-metadata", $"source_codec={metadata.CodecName ?? route.Codec}"]);
        if (!string.IsNullOrWhiteSpace(metadata.EventName))
            arguments.AddRange(["-metadata", $"source_event={metadata.EventName}"]);
        if (!string.IsNullOrWhiteSpace(metadata.EventName ?? metadata.SourceName))
            arguments.AddRange(["-metadata", $"title={metadata.EventName ?? metadata.SourceName}"]);
        arguments.AddRange(format == AudioFormat.Mp3
            ? ["-af", "aformat=channel_layouts=mono|stereo", "-c:a", "libmp3lame", "-q:a", "2",
                "-id3v2_version", "3", "-f", "mp3"]
            : ["-c:a", "libvorbis", "-q:a", "6", "-f", "ogg"]);
        arguments.Add("pipe:1");
        foreach (var argument in arguments) encoder.ArgumentList.Add(argument);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        Process? encoding = null;
        Process? decoding = null;
        try
        {
            encoding = Process.Start(encoder) ?? throw new IOException("FFmpeg could not be started.");
            if (decoder is not null)
                decoding = Process.Start(decoder) ?? throw new IOException($"{decoderName} could not be started.");

            using var stop = timeout.Token.Register(() =>
            {
                Kill(encoding);
                Kill(decoding);
            });
            var encoderError = LastErrorLineAsync(encoding, timeout.Token);
            var decoderError = decoding is null ? Task.FromResult<string?>(null)
                : LastErrorLineAsync(decoding, timeout.Token);
            var decoderExit = decoding?.WaitForExitAsync(timeout.Token) ?? Task.CompletedTask;
            var decoderConsole = decoderOutput is null ? Task.CompletedTask
                : decoding!.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var write = sourcePath is null
                    ? WriteEncoderInputAsync(encoding, decoding, data, decoderExit, decoderOutput, timeout.Token)
                    : Task.CompletedTask;
                var read = CopyEncoderOutputAsync(encoding, output, timeout);
                await Task.WhenAll(write, read, encoding.WaitForExitAsync(timeout.Token), decoderExit,
                    encoderError, decoderError, decoderConsole);
            }
            ct.ThrowIfCancellationRequested();
            if (decoding is not null && decoding.ExitCode != 0)
                return $"{decoderName} exit {decoding.ExitCode}: {await decoderError}";
            if (encoding.ExitCode != 0 || new FileInfo(temporary).Length == 0)
                return $"FFmpeg exit {encoding.ExitCode}: {await encoderError}";

            AtomicFile.Publish(temporary, destination);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return "Audio encoding timed out."; }
        catch (Exception error) { return error.Message; }
        finally
        {
            Kill(encoding);
            Kill(decoding);
            encoding?.Dispose();
            decoding?.Dispose();
            AtomicFile.TryDelete(temporary);
        }
    }

    private static ProcessStartInfo StartInfo(string executable, bool redirectInput = false) => new(executable)
    {
        CreateNoWindow = true,
        RedirectStandardInput = redirectInput,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static async Task WriteEncoderInputAsync(Process encoder, Process? decoder, ReadOnlyMemory<byte> data,
        Task decoderExit, NamedPipeServerStream? decoderOutput, CancellationToken ct)
    {
        var input = encoder.StandardInput.BaseStream;
        try
        {
            if (decoderOutput is not null)
            {
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var connecting = decoderOutput.WaitForConnectionAsync(connection.Token);
                if (await Task.WhenAny(connecting, decoderExit) == decoderExit && !connecting.IsCompleted)
                    await connection.CancelAsync();
                try { await connecting; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
                await decoderOutput.CopyToAsync(input, 65536, ct);
            }
            else if (decoder is null) await input.WriteAsync(data, ct);
            else await decoder.StandardOutput.BaseStream.CopyToAsync(input, 65536, ct);
        }
        catch (IOException)
        {
            // A decoder must not stay blocked on its pipe if FFmpeg rejects the input.
            Kill(decoder);
        }
        finally
        {
            try { input.Dispose(); }
            catch (IOException) { }
        }
    }

    private static async Task CopyEncoderOutputAsync(Process encoder, Stream output, CancellationTokenSource timeout)
    {
        try { await encoder.StandardOutput.BaseStream.CopyToAsync(output, 65536, timeout.Token); }
        catch (IOException)
        {
            await timeout.CancelAsync();
            throw;
        }
    }

    private static async Task<string?> LastErrorLineAsync(Process process, CancellationToken ct)
    {
        string? last = null;
        while (await process.StandardError.ReadLineAsync(ct) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) last = line.Length > 1000 ? line[..1000] : line;
        return last;
    }

    private static async Task WritePortableAsync(ReadOnlyMemory<byte> data, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = AtomicFile.CreateTemporaryPath(destination);
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await stream.WriteAsync(data, ct);
            ct.ThrowIfCancellationRequested();
            AtomicFile.Publish(temporary, destination);
        }
        finally { AtomicFile.TryDelete(temporary); }
    }

    private static void Kill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static async Task<AudioConversionStatus> ConvertAsync(string? executable, string tool, string sourcePath,
        string destination, Func<string, IEnumerable<string>> arguments, CancellationToken ct, bool logFailure = true)
    {
        if (executable is null) return AudioConversionStatus.Unavailable;
        ct.ThrowIfCancellationRequested();

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = AtomicFile.CreateTemporaryPath(destination);
        var info = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments(temporary)) info.ArgumentList.Add(argument);

        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null) return AudioConversionStatus.Failed;

            // A malformed stream can stall a decoder. Drain both pipes while it runs.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            string? diagnostic = null;
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) diagnostic = e.Data;
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(timeout.Token);
            ct.ThrowIfCancellationRequested();
            var output = new FileInfo(temporary);
            if (process.ExitCode != 0 || !output.Exists || output.Length == 0)
            {
                if (logFailure)
                    Log.Warn($"{tool} failed on {Path.GetFileName(sourcePath)} (exit {process.ExitCode})" +
                             (diagnostic is null ? "" : $": {diagnostic}"));
                return AudioConversionStatus.Failed;
            }

            AtomicFile.Publish(temporary, destination);
            return AudioConversionStatus.Converted;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Stop(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            if (logFailure) Log.Warn($"{tool} timed out on {Path.GetFileName(sourcePath)}");
            return AudioConversionStatus.Failed;
        }
        catch (Exception e)
        {
            Stop(process);
            if (logFailure) Log.Warn($"{tool} failed on {Path.GetFileName(sourcePath)}: {e.Message}");
            return AudioConversionStatus.Failed;
        }
        finally
        {
            process?.Dispose();
            AtomicFile.TryDelete(temporary);
        }
    }

    private static void Stop(Process? process)
    {
        try
        {
            if (process is not { HasExited: false }) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
