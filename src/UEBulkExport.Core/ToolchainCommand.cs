namespace UEBulkExport;

internal static class ToolchainCommand
{
    internal const string Usage =
        "UEBulkExport.Cli tools [--out DIR] [--retoc FILE] [--ffmpeg FILE] [--vgmstream FILE] [--oodle FILE] " +
        "[--zlib FILE] [--radadec FILE] [--umodel FILE] [--editor FILE]";

    private static readonly HashSet<string> ExportPathOptions =
        ["--out", "--retoc", "--ffmpeg", "--vgmstream", "--oodle", "--zlib", "--radadec"];

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is ["--help"] or ["-h"])
        {
            Log.Raw(Usage);
            return 0;
        }

        var exportArgs = new List<string>();
        string? uModel = null;
        string? editor = null;
        for (var index = 0; index < args.Length; index += 2)
        {
            var flag = args[index];
            if (index + 1 == args.Length) throw new UserFacingException($"{flag} needs a value.", Usage);
            var value = args[index + 1];
            switch (flag)
            {
                case "--umodel": uModel = value; break;
                case "--editor": editor = value; break;
                default:
                    if (!ExportPathOptions.Contains(flag)) throw new UserFacingException($"Unknown tools option '{flag}'.", Usage);
                    exportArgs.Add(flag);
                    exportArgs.Add(value);
                    break;
            }
        }

        var options = Cli.ParseArguments(exportArgs.ToArray(), ExportPathOptions);
        foreach (var item in await ToolchainManager.InspectAsync(options, uModel, editor, ct))
        {
            var platform = item.Platform switch
            {
                ToolPlatform.Windows => "Windows",
                ToolPlatform.Retoc => "matching build, automatic setup on Windows x64",
                _ => "matching OS and architecture"
            };
            var status = item.Status switch
            {
                ToolStatus.Found => "found",
                ToolStatus.AutomaticSetup => "automatic setup attempted on demand",
                ToolStatus.Unsupported => "unsupported on this OS",
                ToolStatus.NotConfigured => "path not configured; use --umodel or --editor",
                ToolStatus.InvalidPath => "file unavailable; check the path",
                ToolStatus.NotExecutable => "not executable; check file permissions",
                _ => "missing; supply a compatible file"
            };
            Log.Raw($"{item.Name}: {status} | {platform} | {item.Path ?? "--"} | version: {item.Version ?? "unknown"}");
        }
        return 0;
    }
}
