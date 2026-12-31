using System.Diagnostics;
using System.Text.Json;

namespace UEBulkExport;

internal static class BlueprintEditorRestore
{
    private const string StructBridgeName = "UEBulkExportStructBridge";

    public static async Task<string> RestoreAsync(string plan, string editor, string project, string destination,
        CancellationToken ct, string? meshMap = null, string? meshImports = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new UserFacingException(DiagnosticCategory.Tool, "Blueprint restoration through Unreal Editor currently supports Windows.");
        ct.ThrowIfCancellationRequested();
        plan = ExistingPath(plan, "Blueprint reconstruction plan");
        editor = ExistingPath(editor, "Unreal Editor executable", DiagnosticCategory.Tool);
        project = ExistingPath(project, "Target .uproject");
        if (meshMap is not null) meshMap = ExistingPath(meshMap, "Blueprint mesh map");
        if (meshImports is not null) meshImports = ExistingPath(meshImports, "Blueprint mesh import manifest");
        if (!Path.GetExtension(project).Equals(".uproject", StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException("Choose a target .uproject file.");

        using var adapter = typeof(BlueprintEditorRestore).Assembly.GetManifestResourceStream("UEBulkExport.ImportBlueprint")
            ?? throw new UserFacingException(DiagnosticCategory.Tool, "This build is missing the Blueprint import adapter.");
        var projectDirectory = Path.GetDirectoryName(project)!;
        var workspace = Path.Combine(projectDirectory, "Saved", "UEBulkExport", "BlueprintRecovery",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var script = Path.Combine(workspace, "import_blueprint.py");
        await using (var file = File.Create(script))
            await adapter.CopyToAsync(file, ct);
        var report = Path.Combine(workspace, "import-report.json");
        Log.Info($"Blueprint reconstruction log directory: {workspace}");

        var start = new ProcessStartInfo(editor)
        {
            WorkingDirectory = projectDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-run=pythonscript");
        start.ArgumentList.Add("-script=" + script.Replace('\\', '/'));
        foreach (var flag in new[] { "-unattended", "-nop4", "-nosplash", "-NullRHI" })
            start.ArgumentList.Add(flag);
        if (await NeedsStructBridgeAsync(plan, ct))
        {
            var bridge = await BuildStructBridgeAsync(editor, workspace, ct);
            start.ArgumentList.Add("-PLUGIN=" + bridge);
            start.ArgumentList.Add("-EnablePlugins=" + StructBridgeName);
        }
        start.ArgumentList.Add("-abslog=" + Path.Combine(workspace, "unreal.log"));
        start.Environment["UEBULKEXPORT_BLUEPRINT_PLAN"] = plan;
        start.Environment["UEBULKEXPORT_BLUEPRINT_DESTINATION"] = destination;
        start.Environment["UEBULKEXPORT_BLUEPRINT_REPORT"] = report;
        start.Environment["UEBULKEXPORT_BLUEPRINT_MESH_MAP"] = meshMap ?? "";
        start.Environment["UEBULKEXPORT_BLUEPRINT_MESH_IMPORTS"] = meshImports ?? "";

        var exitCode = await RunProcessAsync(start, Path.Combine(workspace, "stdout.log"),
            Path.Combine(workspace, "stderr.log"), ct);
        if (exitCode != 0 || !File.Exists(report))
            throw new UserFacingException(DiagnosticCategory.Tool, $"Unreal Editor did not complete Blueprint reconstruction (exit {exitCode}).",
                $"See {workspace}. Check the Python Editor Script Plugin and required assets in the target UE 5.8 project.");
        await using var reportFile = File.OpenRead(report);
        using var result = await JsonDocument.ParseAsync(reportFile, cancellationToken: ct);
        var import = result.RootElement;
        if (import.TryGetProperty("createdBlueprints", out var group))
            Log.Raw($"Created {group.GetArrayLength()} Blueprints. Asset paths: {report}");
        else
            Log.Raw($"Created Blueprint: {import.GetProperty("createdBlueprint").GetString()}");
        return report;
    }

    private static async Task<bool> NeedsStructBridgeAsync(string plan, CancellationToken ct)
    {
        await using var stream = File.OpenRead(plan);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 128 }, ct);
        var root = document.RootElement;
        return HasStructs(root) || root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("blueprints", out var batch) && batch.ValueKind == JsonValueKind.Array &&
            batch.EnumerateArray().Any(HasStructs);

        static bool HasStructs(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("structs", out var structs) && structs.ValueKind == JsonValueKind.Array &&
            structs.GetArrayLength() > 0;
    }

    private static async Task<string> BuildStructBridgeAsync(string editor, string workspace, CancellationToken ct)
    {
        var engine = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(editor)!, "..", ".."));
        var automationTool = ExistingPath(Path.Combine(engine, "Binaries", "DotNET", "AutomationTool", "AutomationTool.exe"),
            "The Unreal AutomationTool next to the selected editor", DiagnosticCategory.Tool);
        // UBT builds in a generated HostProject and rejects action paths over 260 characters.
        var build = Directory.CreateTempSubdirectory("uebs-");
        try
        {
            var descriptor = await WriteStructBridgeSourcesAsync(Path.Combine(build.FullName, "Source"), ct);
            var package = Path.Combine(build.FullName, "Package");
            var start = new ProcessStartInfo(automationTool)
            {
                WorkingDirectory = build.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "BuildPlugin", "-Plugin=" + descriptor, "-Package=" + package,
                         "-HostPlatforms=Win64", "-NoTargetPlatforms", "-NoP4", "-Unattended" })
                start.ArgumentList.Add(arg);
            var logs = Directory.CreateDirectory(Path.Combine(workspace, "StructBridgeLogs")).FullName;
            start.Environment["uebp_LogFolder"] = logs;
            start.Environment["uebp_FinalLogFolder"] = logs;
            var stdout = Path.Combine(logs, "stdout.log");
            Log.Info("Building the editor bridge for the user-defined Blueprint structures.");
            var exitCode = await RunProcessAsync(start, stdout, Path.Combine(logs, "stderr.log"), ct);
            string[] files = [StructBridgeName + ".uplugin", "Binaries/Win64/UnrealEditor.modules",
                $"Binaries/Win64/UnrealEditor-{StructBridgeName}.dll"];
            if (exitCode != 0 || files.Any(file => !File.Exists(Path.Combine(package, file))))
                throw new UserFacingException(DiagnosticCategory.Tool, $"Unreal AutomationTool could not build the user-defined struct editor bridge (exit {exitCode}).",
                    $"See {stdout}. Unreal Editor 5.8 requires a compatible MSVC toolchain and Windows SDK to build this bridge.");

            var output = Path.Combine(workspace, "StructBridge");
            foreach (var file in files)
            {
                var target = Path.Combine(output, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(package, file), target);
            }
            return Path.Combine(output, files[0]);
        }
        finally
        {
            try { build.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Log.Warn($"Could not remove the temporary struct bridge build at {build.FullName}."); }
        }
    }

    private static async Task<string> WriteStructBridgeSourcesAsync(string source, CancellationToken ct)
    {
        const string resourcePrefix = "UEBulkExport.StructBridge/";
        var assembly = typeof(BlueprintEditorRestore).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(resourcePrefix, StringComparison.Ordinal)))
        {
            var path = Path.Combine(source, resource[resourcePrefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var data = assembly.GetManifestResourceStream(resource)!;
            await using var file = File.Create(path);
            await data.CopyToAsync(file, ct);
        }
        return ExistingPath(Path.Combine(source, StructBridgeName + ".uplugin"), "The struct editor bridge source");
    }

    private static async Task<int> RunProcessAsync(ProcessStartInfo start, string stdoutPath, string stderrPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var stdoutFile = File.Create(stdoutPath);
        await using var stderrFile = File.Create(stderrPath);
        using var process = StartProcess(start);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(stdoutFile);
        var stderr = process.StandardError.BaseStream.CopyToAsync(stderrFile);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when ((error is InvalidOperationException or System.ComponentModel.Win32Exception) && process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally { await Task.WhenAll(stdout, stderr); }

        return process.ExitCode;
    }

    private static Process StartProcess(ProcessStartInfo start)
    {
        var headline = $"Could not start {Path.GetFileName(start.FileName)}.";
        try
        {
            return Process.Start(start) ?? throw new UserFacingException(DiagnosticCategory.Tool, headline);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new UserFacingException(DiagnosticCategory.Tool, headline, error.Message);
        }
    }

    private static string ExistingPath(string path, string description, DiagnosticCategory category = DiagnosticCategory.General) =>
        File.Exists(path) ? Path.GetFullPath(path) : throw new UserFacingException(category, $"{description} is missing.");
}
