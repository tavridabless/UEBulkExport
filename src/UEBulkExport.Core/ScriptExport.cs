using System.Text.Json;
using CUE4Parse.FileProvider.Objects;

namespace UEBulkExport;

internal static class ScriptExportCommand
{
    private static readonly HashSet<string> AllowedOptions = new(StringComparer.Ordinal)
    {
        "--paks", "--out", "--game", "--platform", "--aes", "--oodle", "--zlib", "--include", "--exclude",
        "--paths-file", "--threads", "--max-inflight-mb", "--overwrite", "--dry-run", "--verbose"
    };

    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "/?")
        {
            Log.Raw("Usage: UEBulkExport.Cli scripts --paks <path> --out <dir> [source and filter options]");
            Log.Raw("  --game <version>  --platform <platform>  --aes <key>  --oodle <file>  --zlib <file>");
            Log.Raw("  --include <regex>  --exclude <regex>  --paths-file <file>");
            Log.Raw("  --threads <n>  --max-inflight-mb <n>  --overwrite  --dry-run  --verbose");
            Log.Raw("Copies Lua, JavaScript, TypeScript, AngelScript, Python, and JS/TS source map files from mounted containers.");
            Log.Raw("Source files and bytecode are kept as stored. Output tree and scripts-report.json go under <dir>/Scripts.");
            return 0;
        }

        var options = Cli.ParseArguments(args, AllowedOptions);
        options.Mode = ExportMode.Raw;
        options.ScriptsOnly = true;
        Cli.Prepare(options);
        ct.ThrowIfCancellationRequested();
        options.OutputDirectory = Path.Combine(Path.GetFullPath(options.OutputDirectory), "Scripts");
        Natives.Initialize(options);

        using var exporter = new BulkExporter(options);
        return await exporter.ExportScriptsAsync(ct);
    }
}

public sealed partial class BulkExporter
{
    private const string ScriptReportName = "scripts-report.json";
    private static readonly char[] InvalidScriptNameChars = Path.GetInvalidFileNameChars();
    private static readonly JsonSerializerOptions ScriptReportOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal async Task<int> ExportScriptsAsync(CancellationToken ct)
    {
        Mount(allowEmpty: true);
        var files = SelectFiles(ct, allowEmpty: true,
            predicate: file => file is not OsGameFile && ClassifyScriptPath(file.Path) is not null);
        var coverageIncomplete = Containers.Count == 0 || Containers.Any(container => container.IsLocked);

        if (_options.DryRun)
        {
            PrintPlan(files);
            return coverageIncomplete ? 2 : 0;
        }

        CheckForReparsePoint(_options.OutputDirectory);
        CheckForReparsePoint(StagingBase);
        CheckForReparsePoint(IndexPath);

        var summary = await RunAsync(files, ct, (run, profile) => WriteScriptReport(files, run, profile));
        Log.Raw($"Script report: {Path.Combine(summary.OutputDirectory, ScriptReportName)}");
        return coverageIncomplete ? 2 : summary.ExitCode;
    }

    private void WriteScriptReport(IReadOnlyList<GameFile> files, ExportSummary run, string profile)
    {
        var failures = run.FailedInputPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var completed = run.Cancelled ? ResumeJournal.Load(IndexPath, run.OutputDirectory, profile) : null;
        var entries = new List<ScriptReportEntry>(files.Count);
        foreach (var file in files)
        {
            var kind = ClassifyScriptPath(file.Path)!;
            if (failures.Contains(file.Path))
            {
                entries.Add(new(file.Path, kind, file.Size, "failed", null));
                continue;
            }

            if (completed is not null && (!completed.Contains(file.Path) || !CanUseScriptOutput(file.Path)))
            {
                entries.Add(new(file.Path, kind, file.Size, "pending", null));
                continue;
            }

            var output = OutputPath(file.Path);
            if (kind is ("lua" or "luaBytecode") && ReadLuaBytecodeSignature(output) is { } bytecode)
                kind = bytecode;
            var relative = Path.GetRelativePath(run.OutputDirectory, output).Replace(Path.DirectorySeparatorChar, '/');
            entries.Add(new(file.Path, kind, file.Size, "exported", relative));
        }

        var report = new
        {
            SchemaVersion = 1,
            Scope = "Script files identified by extension in the mounted Unreal virtual filesystem",
            SourceDirectory = _options.PaksDirectory,
            run.Cancelled,
            Containers = Containers.OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
            Selected = files.Count,
            Exported = entries.Count(entry => entry.Status == "exported"),
            Failed = failures.Count,
            Entries = entries
        };
        var staged = Path.Combine(CreateStagingDirectory("scripts"), ScriptReportName);
        using (var stream = File.Create(staged)) JsonSerializer.Serialize(stream, report, ScriptReportOptions);
        AtomicFile.Publish(staged, Path.Combine(run.OutputDirectory, ScriptReportName));
    }

    private static string? ClassifyScriptPath(string path)
    {
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".map", StringComparison.OrdinalIgnoreCase)) return ClassifyScriptExtension(extension);
        var scriptExtension = Path.GetExtension(path[..^extension.Length]);
        return ClassifyScriptExtension(scriptExtension) is "javaScript" or "typeScript" ? "sourceMap" : null;
    }

    private static string? ClassifyScriptExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".lua" => "lua",
        ".luac" => "luaBytecode",
        ".js" or ".jsx" or ".cjs" or ".mjs" => "javaScript",
        ".ts" or ".tsx" or ".cts" or ".mts" => "typeScript",
        ".as" => "angelScript",
        ".py" => "python",
        ".pyc" => "pythonBytecode",
        _ => null
    };

    private static string? ReadLuaBytecodeSignature(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            var count = stream.ReadAtLeast(header, header.Length, false);
            if (header[..count].StartsWith("\u001bLua"u8)) return "luaBytecode";
            if (header[..count].StartsWith("\u001bLJ"u8)) return "luaJitBytecode";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The filename still identifies the Lua entry when its header is unavailable.
        }

        return null;
    }

    private bool CanUseScriptOutput(string path)
    {
        try { _ = OutputPath(path); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void ValidateScriptOutputPath(string containerPath, string relative, string output, string root)
    {
        if (!relative.Replace(Path.DirectorySeparatorChar, '/').Equals(containerPath, StringComparison.Ordinal) ||
            containerPath.Split('/').Any(part => part.IndexOfAny(InvalidScriptNameChars) >= 0 ||
                part.EndsWith(' ') || part.EndsWith('.')))
            throw new IOException($"The script path cannot be preserved in the export folder: {containerPath}");

        for (var path = output; path != root; path = Path.GetDirectoryName(path)!)
            CheckForReparsePoint(path);
    }

    private static void CheckForReparsePoint(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"The script output path contains a symbolic link or junction: {path}");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // A new output path has no existing filesystem state to validate.
        }
    }

    private sealed record ScriptReportEntry(string Path, string Kind, long SourceBytes, string Status, string? OutputPath);
}
