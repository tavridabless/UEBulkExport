using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UEBulkExport;

public sealed record BlueprintProjectRecoveryResult(string OutputDirectory, string? ProjectPath,
    BlueprintBatchReconstructionResult BlueprintCoverage, bool HasGaps)
{
    public string? AudioDirectory { get; init; }
    public string? AudioErrorReport { get; init; }
}

public static class BlueprintProjectRecovery
{
    private const string BlueprintDestination = "/Game/RecoveredBlueprints";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<BlueprintProjectRecoveryResult> RecoverAsync(BlueprintRecoveryReport report, string editor,
        string output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return RecoverAsync(report, null, new(), editor, output, null, false, cancellationToken, null, resume: false);
    }

    public static Task<BlueprintProjectRecoveryResult> RecoverAsync(BlueprintRecoveryReport report, Options source,
        string editor, string output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(source);
        return RecoverAsync(report, source, new(), editor, output, null, false, cancellationToken, null,
            IsResumeWorkspace(output));
    }

    public static bool IsResumeWorkspace(string output) => BlueprintDumpWorkspace.Exists(output);

    public static Task<BlueprintProjectRecoveryResult> ResumeAsync(Options source, string editor, string workspace,
        CancellationToken cancellationToken = default) =>
        RecoverAsync(null, source, new(), editor, workspace, null, false, cancellationToken, null, resume: true);

    internal static Task<BlueprintProjectRecoveryResult> RecoverAsync(Options source, BlueprintRecoveryLimits limits,
        string editor, string output, string? managedDirectory, bool decompile, CancellationToken ct, string? meshMap,
        bool resume = false) =>
        RecoverAsync(null, source, limits, editor, output, managedDirectory, decompile, ct, meshMap, resume);

    private static async Task<BlueprintProjectRecoveryResult> RecoverAsync(BlueprintRecoveryReport? snapshot,
        Options? source, BlueprintRecoveryLimits limits, string editor, string output, string? managedDirectory,
        bool decompile, CancellationToken ct, string? meshMap, bool resume)
    {
        if (!OperatingSystem.IsWindows())
            throw new UserFacingException("Blueprint dump requires Unreal Editor 5.8 on Windows.");
        if (!File.Exists(editor))
            throw new UserFacingException("The Unreal Editor executable is missing.");
        if (managedDirectory is not null && !Directory.Exists(managedDirectory))
            throw new UserFacingException("The managed assembly directory is missing.");
        if (meshMap is not null && !File.Exists(meshMap))
            throw new UserFacingException("The Blueprint mesh map is missing.");
        ct.ThrowIfCancellationRequested();

        BlueprintRecovery.ValidateLimits(limits);
        var exportAudio = source is { ConvertAudio: true, AudioFormat: AudioFormat.Ogg or AudioFormat.Mp3 };
        var resolved = source is null ? null : BlueprintRecovery.ResolveSource(source, ct);
        var sourceIdentity = resolved is null ? null : BlueprintRecovery.GetSourceIdentity(resolved);
        if (resolved is not null && snapshot?.SourceIdentity is { } inspectedIdentity && sourceIdentity != inspectedIdentity)
            throw new UserFacingException("The Blueprint source changed since inspection. Run the coverage inspection again.");
        var profile = BlueprintRecoveryCheckpoint.Fingerprint(new
        {
            Source = sourceIdentity,
            Limits = limits,
            Editor = InputFile(editor),
            MeshMap = meshMap is null ? null : InputFile(meshMap),
            ManagedDirectory = managedDirectory is null ? null : Path.GetFullPath(managedDirectory),
            Decompile = decompile,
            AudioFormat = exportAudio ? new
            {
                source!.AudioFormat,
                source.DumpFailedAudioRaw,
                Pipeline = 3,
                CriHcaKey = source.CriHcaKeyPath is { } key ? CriHcaKeyFile.Fingerprint(key) : null,
                LooseInputs = AudioInputs.Fingerprints(resolved!.PaksDirectory,
                    resume ? Path.GetDirectoryName(Path.GetFullPath(output)) : output, ct).ToArray()
            } : null
        });
        using var job = BlueprintDumpWorkspace.Open(output, resume, profile);
        var workspace = job.DirectoryPath;
        Log.Raw($"Recovery output: {workspace}");
        var checkpoints = Path.Combine(workspace, ".checkpoints");
        var inspectionPath = Path.Combine(checkpoints, $"inspection-{BlueprintRecoveryCheckpoint.InspectionProjection}.json");
        var resultPath = Path.Combine(workspace, "recovery-result.json");
        var reportPath = Path.Combine(workspace, "blueprint-report.json");
        var mapPath = Path.Combine(workspace, "blueprint-dependencies.json");
        var planPath = Path.Combine(workspace, "blueprint-plan.json");
        var meshImports = Path.Combine(workspace, "mesh-imports.json");
        if (resume && managedDirectory is null && job.ReadStage<CompletedStage>("complete") is { } completed &&
            (!completed.MeshPrepared || job.ReadStage<MeshStage>("mesh") is not null))
        {
            var savedEditor = completed.ProjectPublished ? job.ReadStage<EditorStage>("editor") : null;
            var savedProject = job.ResolveOutput(savedEditor?.Project);
            if (!completed.ProjectPublished || savedProject is not null && job.ResolveOutput(savedEditor?.Report) is not null)
            {
                ct.ThrowIfCancellationRequested();
                Log.Raw($"Recovery output already complete: {workspace}");
                return new BlueprintProjectRecoveryResult(workspace, savedProject, completed.Coverage, completed.HasGaps)
                {
                    AudioDirectory = completed.AudioExported ? Path.Combine(workspace, "Audio") : null
                };
            }
        }
        BlueprintBatchReconstructionResult? coverage = null;
        BlueprintAudioExport? audio = null;
        ManagedDump? managed = null;
        MeshStage? mesh = null;
        var editorMeshWarnings = 0;
        string? project = null, importReport = null;
        var status = "Failed";
        var cacheable = false;
        string planIdentity;
        try
        {
            if (resume)
            {
                snapshot = BlueprintRecoveryCheckpoint.Read<BlueprintRecoveryReport>(inspectionPath) ?? snapshot;
                if (snapshot is null &&
                    BlueprintRecoveryCheckpoint.Read<BlueprintRecoveryReport>(Path.Combine(checkpoints, "inspection-2.json")) is { } prior &&
                    BlueprintRecoveryCheckpoint.CanReuseLegacyInspection(prior, 2))
                    snapshot = prior;
                if (snapshot is null &&
                    BlueprintRecoveryCheckpoint.Read<BlueprintRecoveryReport>(Path.Combine(checkpoints, "inspection.json")) is { } legacy &&
                    BlueprintRecoveryCheckpoint.CanReuseLegacyInspection(legacy, 0))
                    snapshot = legacy;
            }
            else if (snapshot is not null) BlueprintRecoveryCheckpoint.Write(inspectionPath, snapshot);

            using (var archive = snapshot is null ? BlueprintRecovery.OpenResolvedSource(resolved!, ct) : null)
            {
                var report = snapshot ?? BlueprintRecovery.ReadReport(archive!, limits, ct, Path.Combine(checkpoints, "packages"));
                if (resolved is not null && snapshot is null && sourceIdentity != BlueprintRecovery.GetSourceIdentity(resolved))
                    throw new UserFacingException("The Blueprint source changed during recovery. Start a new recovery.");
                BlueprintRecovery.WriteReport(report, reportPath);
                BlueprintRecovery.WriteDependencyMap(report, mapPath);
                var plan = BlueprintRecovery.WriteBatchPlan(report, planPath, ct);
                coverage = plan.Coverage!.Summary;
                cacheable = report.PackagesFailed == 0;
                using (var planStream = File.OpenRead(planPath))
                    planIdentity = Convert.ToHexString(await SHA256.HashDataAsync(planStream, ct));
                if (source is not null)
                    mesh = await PrepareMeshesAsync(plan, source, archive, job, planIdentity, meshImports, meshMap, ct);
                if (exportAudio)
                {
                    using var separate = archive is null ? BlueprintRecovery.OpenResolvedSource(resolved!, ct) : null;
                    separate?.Mount();
                    audio = await (archive ?? separate!).ExportBlueprintAudioAsync(source!, workspace, ct);
                    ct.ThrowIfCancellationRequested();
                    Log.Raw($"Audio: {audio.Files} {audio.Format} files in {Path.Combine(workspace, audio.Directory)}.");
                }
            }
            Log.Raw($"Blueprints in plan: {coverage.ClassesIncluded}/{coverage.ClassesInspected}. " +
                    $"Functions reconstructed: {coverage.FunctionsReconstructed}; stubs: {coverage.FunctionsStubbed}. " +
                    $"Events reconstructed: {coverage.EventsReconstructed}; components: {coverage.ComponentsReconstructed}; " +
                    $"component overrides: {coverage.ComponentOverridesReconstructed}.");

            if (managedDirectory is not null)
            {
                managed = RecoverManaged(Path.GetFullPath(managedDirectory), job, decompile, ct);
                Log.Raw($"Verified original C# documents: {managed.VerifiedDocuments} in {managed.Assemblies.Count} managed or unreadable inputs.");
                if (decompile) Log.Raw($"Decompiled C# projects: {managed.DecompiledProjects}.");
            }
            if (coverage.ClassesIncluded > 0)
            {
                var restored = job.ReadStage<EditorStage>("editor");
                if (restored?.PlanIdentity == planIdentity)
                {
                    project = job.ResolveOutput(restored.Project);
                    importReport = job.ResolveOutput(restored.Report);
                }
                if (project is null || importReport is null)
                {
                    (project, importReport) = await RestoreProjectAsync(workspace, planPath, editor, meshMap,
                        mesh is not null ? meshImports : null, ct);
                    var projectDirectory = Path.GetDirectoryName(project)!;
                    var files = EnumerateOutputs(Path.Combine(projectDirectory, "Content"))
                        .Concat(EnumerateOutputs(Path.Combine(projectDirectory, "Config"))).Append(project).Append(importReport);
                    job.WriteStage("editor", new EditorStage(planIdentity, Path.GetRelativePath(workspace, project),
                        Path.GetRelativePath(workspace, importReport)), files);
                }
                if (mesh is not null)
                {
                    using var file = File.OpenRead(importReport);
                    using var nativeReport = await JsonDocument.ParseAsync(file, cancellationToken: ct);
                    if (nativeReport.RootElement.TryGetProperty("meshWarnings", out var warnings))
                        editorMeshWarnings = warnings.GetArrayLength();
                }
                Log.Raw($"Blueprint reconstruction report: {importReport}");
            }
            var partial = coverage.HasGaps || managed is { HasGaps: true } || mesh is { Warnings: > 0 } || editorMeshWarnings > 0 ||
                audio is { HasGaps: true };
            status = partial ? "Partial" : "Restored";
            if (partial) Log.Raw("Recovery is partial. See recovery-result.json for the coverage and diagnostics reports.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = "Cancelled";
            throw;
        }
        finally
        {
            AtomicFile.WriteAllBytes(resultPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                status,
                project = ExistingRelativePath(project),
                blueprintReport = ExistingRelativePath(reportPath),
                dependencyMap = ExistingRelativePath(mapPath),
                blueprintPlan = ExistingRelativePath(planPath),
                blueprintImportReport = ExistingRelativePath(importReport),
                meshImports = mesh is not null || status is "Failed" or "Cancelled" ? ExistingRelativePath(meshImports) : null,
                meshWarnings = mesh?.Warnings ?? 0,
                editorMeshWarnings,
                blueprintCoverage = coverage,
                audio,
                managedSource = managed
            }, Json));
        }

        var hasGaps = status == "Partial";
        if (cacheable && managedDirectory is null && audio is not { HasGaps: true })
        {
            IEnumerable<string> outputs = [resultPath, reportPath, mapPath, planPath];
            if (audio is not null) outputs = outputs.Concat(EnumerateOutputs(Path.Combine(workspace, audio.Directory)));
            job.WriteStage("complete", new CompletedStage(coverage!, hasGaps, project is not null, mesh is not null,
                audio is not null), outputs);
        }
        return new BlueprintProjectRecoveryResult(workspace, project, coverage!, hasGaps)
        {
            AudioDirectory = audio is null ? null : Path.Combine(workspace, audio.Directory),
            AudioErrorReport = audio?.ErrorReport is { } errors ? Path.Combine(workspace, errors) : null
        };

        string? ExistingRelativePath(string? path) => File.Exists(path) ? Path.GetRelativePath(workspace, path!) : null;
    }

    private static object InputFile(string path)
    {
        var file = new FileInfo(path);
        return new { file.FullName, file.Length, Modified = file.LastWriteTimeUtc.Ticks };
    }

    private static IEnumerable<string> EnumerateOutputs(string path) => Directory.Exists(path)
        ? Directory.EnumerateFiles(path, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        : [];

    private sealed record EditorStage(string PlanIdentity, string Project, string Report);
    private sealed record MeshStage(string PlanIdentity, int Warnings);
    private sealed record CompletedStage(BlueprintBatchReconstructionResult Coverage, bool HasGaps, bool ProjectPublished,
        bool MeshPrepared, bool AudioExported);

    private static async Task<MeshStage?> PrepareMeshesAsync(BlueprintLinkedReconstructionPlan plan, Options source,
        BulkExporter? mounted, BlueprintDumpWorkspace job, string planIdentity, string manifestPath, string? meshMap,
        CancellationToken ct)
    {
        if (job.ReadStage<MeshStage>("mesh") is { } cached && cached.PlanIdentity == planIdentity) return cached;
        var workspace = job.DirectoryPath;
        var referenced = plan.Blueprints.SelectMany(blueprint =>
                (blueprint.Components ?? []).Select(component => component.StaticMesh)
                .Concat((blueprint.ComponentOverrides ?? []).Select(component => component.StaticMesh)))
            .OfType<string>().Where(mesh => mesh.StartsWith("/Game/", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        var skeletalReferences = plan.Blueprints.SelectMany(blueprint => blueprint.Components ?? [])
            .Select(component => component.Skeletal).OfType<BlueprintSkeletalSettings>().Distinct().ToArray();
        if (meshMap is not null)
        {
            var mapped = ReadMappedMeshes(meshMap);
            referenced = referenced.Where(mesh => !mapped.Contains(mesh)).ToArray();
        }
        if (referenced.Length == 0 && skeletalReferences.Length == 0) return null;
        using var separate = mounted is null ? BlueprintRecovery.OpenSource(source, ct) : null;
        separate?.Mount();
        var exporter = mounted ?? separate!;
        var geometryDirectory = Path.Combine(workspace, "MeshGeometry");
        var transfer = await exporter.ExtractBlueprintMeshesAsync(referenced, geometryDirectory, ct);
        var skeletal = skeletalReferences.Length > 0
            ? await exporter.ExtractBlueprintSkeletalAsync(skeletalReferences, geometryDirectory, ct)
            : BlueprintSkeletalExtraction.Empty;
        var meshes = transfer.Meshes.Select(mesh => mesh with
        {
            GeometryPath = RelativeAssetPath(mesh.GeometryPath),
            Lods = mesh.Lods.Select(lod => lod with { GeometryPath = RelativeAssetPath(lod.GeometryPath) }).ToArray()
        }).ToArray();
        var textures = transfer.Textures.Select(texture => texture with { FilePath = RelativeAssetPath(texture.FilePath) }).ToArray();
        AtomicFile.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            meshes,
            skeletal.Skeletons,
            skeletalMeshes = skeletal.Meshes.Select(mesh => mesh with { GeometryPath = RelativeAssetPath(mesh.GeometryPath) }),
            animations = skeletal.Animations.Select(animation => animation with { TracksPath = RelativeAssetPath(animation.TracksPath) }),
            transfer.Materials,
            textures,
            issues = transfer.Issues,
            warnings = transfer.Warnings.Concat(skeletal.Warnings)
        }, Json));
        Log.Raw($"Static meshes prepared: {meshes.Length}/{referenced.Length}. " +
                $"Materials: {transfer.Materials.Count}; textures: {textures.Length}; transfer warnings: {transfer.Warnings.Count}.");
        if (skeletalReferences.Length > 0)
            Log.Raw($"Skeletal assets prepared: {skeletal.Meshes.Count} meshes, {skeletal.Skeletons.Count} skeletons, " +
                    $"{skeletal.Animations.Count} animations. Transfer warnings: {skeletal.Warnings.Count}.");
        if (transfer.Issues.Count > 0)
            throw new UserFacingException($"Could not prepare {transfer.Issues.Count} referenced static meshes.",
                $"See {manifestPath} or use --mesh-map for an available editor asset.");
        var outputs = transfer.Meshes.SelectMany(mesh => mesh.Lods.Select(lod => lod.GeometryPath).Prepend(mesh.GeometryPath))
            .Concat(transfer.Textures.Select(texture => texture.FilePath)).Concat(skeletal.Meshes.Select(mesh => mesh.GeometryPath))
            .Concat(skeletal.Animations.Select(animation => animation.TracksPath)).Append(manifestPath).Distinct(StringComparer.OrdinalIgnoreCase);
        var stage = new MeshStage(planIdentity, transfer.Warnings.Count + skeletal.Warnings.Count);
        job.WriteStage("mesh", stage, outputs);
        return stage;

        string RelativeAssetPath(string path) => Path.GetRelativePath(workspace, path).Replace('\\', '/');
    }

    private static HashSet<string> ReadMappedMeshes(string meshMap)
    {
        try
        {
            using var file = File.OpenRead(meshMap);
            using var document = JsonDocument.Parse(file);
            var root = document.RootElement;
            if (!root.TryGetProperty("meshes", out var meshes) || meshes.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            return meshes.EnumerateObject().Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw new UserFacingException("The Blueprint mesh map could not be read.", "Use a JSON file with a meshes object.");
        }
    }

    private static async Task<(string Project, string Report)> RestoreProjectAsync(string workspace, string plan,
        string editor, string? meshMap, string? meshImports, CancellationToken ct)
    {
        var destination = Path.Combine(workspace, "Project");
        if (Directory.Exists(destination) || File.Exists(destination))
            destination = Path.Combine(workspace, "Project-" + Guid.NewGuid().ToString("N")[..8]);
        // UE 5.8 Interchange requires 60 characters of headroom in the legacy Windows
        // 260-character path budget before it can import, even for short asset names.
        var attempt = Path.Combine(workspace, ".project-" + Guid.NewGuid().ToString("N")[..8]);
        var useShortPath = meshImports is not null && Path.Combine(attempt, "Content").Length + 1 > 200;
        var staging = useShortPath ? Directory.CreateTempSubdirectory("UEBulkMesh-").FullName :
            Directory.CreateDirectory(attempt).FullName;
        var removeStaging = true;
        try
        {
            var project = CreateEditorProject(staging);
            var report = await BlueprintEditorRestore.RestoreAsync(plan, editor, project, BlueprintDestination,
                ct, meshMap, meshImports);
            ct.ThrowIfCancellationRequested();
            var relativeReport = Path.GetRelativePath(staging, report);
            PublishDirectory(staging, destination, ct);
            return (Path.Combine(destination, Path.GetFileName(project)), Path.Combine(destination, relativeReport));
        }
        catch (UserFacingException error) when (Directory.Exists(Path.Combine(staging, "Saved", "UEBulkExport")))
        {
            var diagnostics = Path.Combine(workspace, "EditorDiagnostics-" + Guid.NewGuid().ToString("N")[..8]);
            try { PublishDirectory(Path.Combine(staging, "Saved", "UEBulkExport"), diagnostics, CancellationToken.None); }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Temporary editor logs were left in {staging}: {copyError.Message}");
                removeStaging = false;
            }
            if (!removeStaging) throw;
            throw new UserFacingException(error.Headline, $"See the Unreal Editor logs in {diagnostics}.");
        }
        finally
        {
            if (removeStaging) CleanStaging(staging);
        }
    }

    private static string CreateEditorProject(string directory)
    {
        var config = Path.Combine(directory, "Config");
        Directory.CreateDirectory(config);
        var project = Path.Combine(directory, "RecoveredProject.uproject");
        File.WriteAllText(project, """
            {
              "FileVersion": 3,
              "EngineAssociation": "5.8",
              "Plugins": [
                { "Name": "PythonScriptPlugin", "Enabled": true }
              ]
            }
            """);
        // The generated project uses the installed disk cache even when local Zen is unavailable.
        File.WriteAllText(Path.Combine(config, "DefaultEngine.ini"), """
            [DerivedDataCacheGraphs]
            Installed=(InstalledProjectPak,EnginePak=InstalledEnginePak,Local=InstalledLocal)
            """);
        return project;
    }

    private static void PublishDirectory(string source, string destination, CancellationToken ct)
    {
        if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(source, destination);
            return;
        }

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        Directory.CreateDirectory(temporary);
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(source, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                var output = Path.Combine(temporary, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.Copy(path, output);
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(temporary, destination);
        }
        finally { CleanStaging(temporary); }
    }

    private static void CleanStaging(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not remove recovery staging directory {path}: {error.Message}");
        }
    }

    private static ManagedDump RecoverManaged(string input, BlueprintDumpWorkspace job, bool decompile, CancellationToken ct)
    {
        var assemblies = new List<ManagedDumpAssembly>();
        var nativeBinaries = 0;
        var folders = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false };
        var workspace = job.DirectoryPath;
        var sourceOutput = Path.Combine(workspace, "CSharp");
        var inputs = Directory.EnumerateFiles(input, "*", folders).Where(IsManagedInput)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var profile = BlueprintRecoveryCheckpoint.Fingerprint(inputs.Select(InputFile).ToArray());
        var candidates = inputs.Where(path => !Path.GetExtension(path).Equals(".pdb", StringComparison.OrdinalIgnoreCase)).ToArray();
        var referenceDirectories = decompile
            ? candidates.Select(path => Path.GetDirectoryName(path)!).Prepend(input)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(input, path);
            try
            {
                using (var pe = new PEReader(File.OpenRead(path)))
                {
                    if (!pe.HasMetadata)
                    {
                        nativeBinaries++;
                        continue;
                    }
                }
                var stage = "managed-" + BlueprintRecoveryCheckpoint.Fingerprint(relative);
                var cached = job.ReadStage<ManagedAssemblyStage>(stage);
                if (cached?.Profile == profile)
                {
                    assemblies.Add(cached.Assembly);
                    continue;
                }
                var assembly = RecoverAssembly(path, relative, sourceOutput, referenceDirectories, workspace, decompile, ct);
                var outputs = new[] { assembly.Report?.OutputDirectory, assembly.Decompiled?.OutputDirectory }.OfType<string>()
                    .SelectMany(directory => EnumerateOutputs(Path.Combine(workspace, directory)));
                job.WriteStage(stage, new ManagedAssemblyStage(profile, assembly), outputs);
                assemblies.Add(assembly);
            }
            catch (Exception error) when (error is UserFacingException or IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                assemblies.Add(new ManagedDumpAssembly(relative, null, error.Message));
            }
        }
        return new ManagedDump(assemblies, nativeBinaries);

        bool IsManagedInput(string path)
        {
            ct.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(path);
            return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static ManagedDumpAssembly RecoverAssembly(string path, string relative, string sourceOutput,
        IReadOnlyList<string> referenceDirectories, string workspace, bool decompile, CancellationToken ct)
    {
        ManagedSourceReport? report = null;
        string? originalError = null;
        try
        {
            report = ManagedSourceRecovery.Run(path, outputParent: sourceOutput, ct: ct);
            if (report.OutputDirectory is { } directory)
                report = report with { OutputDirectory = Path.GetRelativePath(workspace, directory) };
        }
        catch (UserFacingException error)
        {
            originalError = error.Message;
        }
        if (!decompile || report is { Verified: > 0 })
            return new ManagedDumpAssembly(relative, report, originalError);

        try
        {
            var restored = ManagedSourceDecompilation.Run(path, sourceOutput, referenceDirectories, ct);
            return new ManagedDumpAssembly(relative, report, originalError, restored with
            {
                OutputDirectory = Path.GetRelativePath(workspace, restored.OutputDirectory),
                ProjectPath = Path.GetRelativePath(workspace, restored.ProjectPath)
            });
        }
        catch (UserFacingException error)
        {
            return new ManagedDumpAssembly(relative, report, originalError, DecompilationError: error.Message);
        }
    }

    private sealed record ManagedDumpAssembly(string Path, ManagedSourceReport? Report, string? Error,
        ManagedSourceDecompilationReport? Decompiled = null, string? DecompilationError = null)
    {
        public bool HasGaps => Decompiled is { } fallback ? fallback.HasGaps :
            Report is not { Verified: > 0 } source || source.DocumentLimitReached || source.Documents.Count != source.Verified;
    }

    private sealed record ManagedAssemblyStage(string Profile, ManagedDumpAssembly Assembly);

    private sealed record ManagedDump(IReadOnlyList<ManagedDumpAssembly> Assemblies, int NativeBinariesSkipped)
    {
        public int VerifiedDocuments => Assemblies.Sum(item => item.Report?.Verified ?? 0);
        public int DecompiledProjects => Assemblies.Count(item => item.Decompiled is not null);
        public bool HasGaps => Assemblies.Count == 0 || Assemblies.Any(item => item.HasGaps);
    }
}
