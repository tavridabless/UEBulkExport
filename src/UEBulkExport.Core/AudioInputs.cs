using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Versions;

namespace UEBulkExport;

internal static class AudioInputs
{
    private static readonly HashSet<string> StreamExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "ac3", "adpcm", "adx", "aif", "aiff", "at9", "binka", "caf", "dsp", "flac", "hca", "lopus", "m4a",
        "mp3", "oga", "ogg", "opus", "rada", "ueba", "ueopus", "w64", "wav", "wem", "wma", "xma", "xma2"
    };

    public static bool IsWwiseBank(string extension) => extension is "bnk" or "pck";
    public static bool IsSubsongBank(string extension) => extension is "bank" or "fsb" or "acb" or "awb";
    public static bool IsVideo(string extension) => extension is "bk2" or "bik" or "usm" or "mp4" or "webm" or "mov" or "mkv";

    public static bool Matches(string extension)
    {
        var format = extension.TrimStart('.').ToLowerInvariant();
        return StreamExtensions.Contains(format) || IsWwiseBank(format) || IsSubsongBank(format) || IsVideo(format);
    }

    public static IEnumerable<GameFile> Discover(Options options, CancellationToken ct)
    {
        var root = ProjectDirectory(options.PaksDirectory, out var project);
        if (root is null) yield break;
        var mount = project ? root.Name + "/" : "LooseFiles/";
        var versions = new VersionContainer(options.Game, options.Platform);
        foreach (var info in Enumerate(root, options.OutputDirectory, ct))
            yield return new OsGameFile(root, info, mount, versions);
    }

    public static IEnumerable<string> Fingerprints(string paksDirectory, string? outputDirectory,
        CancellationToken ct = default)
    {
        if (ProjectDirectory(paksDirectory, out _) is not { } root) yield break;
        foreach (var file in Enumerate(root, outputDirectory, ct, includeKeys: true).OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase))
            yield return $"{Path.GetRelativePath(root.FullName, file.FullName)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }

    private static DirectoryInfo? ProjectDirectory(string paksDirectory, out bool isProject)
    {
        isProject = false;
        if (!Directory.Exists(paksDirectory)) return null;
        var directory = new DirectoryInfo(paksDirectory);
        if (!directory.Name.Equals("Paks", StringComparison.OrdinalIgnoreCase) ||
            directory.Parent is not { Parent: { } project } content ||
            !content.Name.Equals("Content", StringComparison.OrdinalIgnoreCase)) return directory;
        isProject = true;
        return project;
    }

    internal static bool IsHcaKeyPath(string path) => path.EndsWith(".hcakey", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<FileInfo> Enumerate(DirectoryInfo root, string? outputDirectory, CancellationToken ct,
        bool includeKeys = false)
    {
        var output = string.IsNullOrWhiteSpace(outputDirectory) ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory)) + Path.DirectorySeparatorChar;
        var scan = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var file in root.EnumerateFiles("*", scan))
        {
            ct.ThrowIfCancellationRequested();
            if (output is not null && file.FullName.StartsWith(output, StringComparison.OrdinalIgnoreCase)) continue;
            if (Matches(file.Extension) || includeKeys && IsHcaKeyPath(file.Name)) yield return file;
        }
    }
}
