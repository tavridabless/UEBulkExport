using System.Diagnostics;

namespace UEBulkExport;

internal enum ToolStatus { Found, Missing, NotConfigured, InvalidPath, NotExecutable, AutomaticSetup, Unsupported }
internal enum ToolPlatform { MatchingBuild, Windows, Retoc }

internal sealed record ToolDiagnostic(string Name, ToolStatus Status, ToolPlatform Platform,
    string? Path = null, string? Version = null);

/// <summary>Reports what the existing resolvers can find without loading libraries or running helpers.</summary>
internal static class ToolchainManager
{
    internal static async Task<IReadOnlyList<ToolDiagnostic>> InspectAsync(
        Options options, string? uModel, string? editor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dirs = Natives.CandidateDirectories(options).Where(Directory.Exists).ToArray();
        var windows = OperatingSystem.IsWindows();
        var retoc = await InspectRetocAsync(options.RetocPath, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        return
        [
            retoc,
            InspectExecutable("FFmpeg", "ffmpeg", options.FFmpegPath, dirs),
            InspectExecutable("vgmstream", "vgmstream-cli", options.VgmStreamPath, dirs),
            InspectExecutable("Bink Audio Decoder", "binkadec", null, dirs, windows),
            InspectExecutable("RAD Audio Decoder", "radadec", options.RadAudioDecoderPath, dirs, windows),
            Inspect("Oodle", ToolPlatform.MatchingBuild, options.OodlePath, () => Natives.FindOodle(null, dirs), setupAvailable: true),
            Inspect("zlib-ng", ToolPlatform.MatchingBuild, options.ZlibPath, () => Natives.FindZlib(null, dirs), setupAvailable: true),
            Inspect("Detex", ToolPlatform.MatchingBuild, null, () => Natives.FindDetex(dirs), setupAvailable: true),
            Inspect("CUE4Parse-Natives", ToolPlatform.MatchingBuild, null, () => Natives.FindConversionHelper(dirs),
                setupAvailable: windows),
            Inspect("UE Viewer (UModel)", ToolPlatform.Windows, uModel, supported: windows, executable: true,
                missingStatus: ToolStatus.NotConfigured),
            Inspect("Unreal Editor", ToolPlatform.Windows, editor, supported: windows, executable: true,
                missingStatus: ToolStatus.NotConfigured)
        ];
    }

    private static ToolDiagnostic InspectExecutable(string name, string command, string? path,
        string[] dirs, bool? windowsSupported = null) =>
        Inspect(name, windowsSupported.HasValue ? ToolPlatform.Windows : ToolPlatform.MatchingBuild, path,
            () => Audio.ResolveExecutable(null, command, dirs), supported: windowsSupported != false, executable: true);

    private static async Task<ToolDiagnostic> InspectRetocAsync(string? path, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(path))
            return Inspect("retoc", ToolPlatform.Retoc, path, executable: true);
        if (!Retoc.SupportsAutomaticSetup)
            return new ToolDiagnostic("retoc", ToolStatus.Missing, ToolPlatform.Retoc);

        try
        {
            if (await Retoc.IsVerifiedCacheAsync(ct).ConfigureAwait(false))
                return new ToolDiagnostic("retoc", ToolStatus.Found, ToolPlatform.Retoc,
                    Retoc.CachedExecutablePath, Retoc.BundledVersion);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Conversion will retry automatic setup if this cache is unavailable.
        }

        return new ToolDiagnostic("retoc", ToolStatus.AutomaticSetup, ToolPlatform.Retoc,
            Retoc.CachedExecutablePath, Retoc.BundledVersion);
    }

    private static ToolDiagnostic Inspect(string name, ToolPlatform platform, string? configuredPath,
        Func<string?>? discover = null, bool supported = true, bool executable = false, bool setupAvailable = false,
        ToolStatus missingStatus = ToolStatus.Missing)
    {
        if (!supported) return new ToolDiagnostic(name, ToolStatus.Unsupported, platform);
        var path = string.IsNullOrWhiteSpace(configuredPath) ? discover?.Invoke() : configuredPath;
        if (path is null)
            return new ToolDiagnostic(name, setupAvailable ? ToolStatus.AutomaticSetup : missingStatus, platform);
        if (!File.Exists(path)) return new ToolDiagnostic(name, ToolStatus.InvalidPath, platform, path);
        path = Path.GetFullPath(path);

        if (executable && !OperatingSystem.IsWindows())
        {
            try
            {
                const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((File.GetUnixFileMode(path) & execute) == 0)
                    return new ToolDiagnostic(name, ToolStatus.NotExecutable, platform, path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new ToolDiagnostic(name, ToolStatus.InvalidPath, platform, path);
            }
        }

        return new ToolDiagnostic(name, ToolStatus.Found, platform, path, ReadVersion(path));
    }

    private static string? ReadVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(info.ProductVersion)) return info.ProductVersion.Trim();
            if (!string.IsNullOrWhiteSpace(info.FileVersion)) return info.FileVersion.Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // File version metadata is optional.
        }

        return null;
    }
}
