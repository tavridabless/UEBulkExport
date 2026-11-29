namespace UEBulkExport;

internal sealed class BlueprintDumpWorkspace(string directory, FileStream runLock) : IDisposable
{
    private const string Marker = "blueprint-checkpoint.json";
    private const int Version = 1;

    public string DirectoryPath { get; } = directory;

    public static bool Exists(string directory) => File.Exists(Path.Combine(directory, Marker));

    public static BlueprintDumpWorkspace Open(string output, bool resume, string profile)
    {
        var directory = Path.GetFullPath(output);
        if (resume)
        {
            if (!Exists(directory))
                throw new UserFacingException("Choose a Blueprint recovery workspace containing blueprint-checkpoint.json.");
        }
        else
        {
            directory = Path.Combine(directory, "recovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        FileStream runLock;
        try { runLock = new FileStream(Path.Combine(directory, ".recovery.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException error)
        {
            throw new UserFacingException("The Blueprint recovery workspace could not be locked.",
                $"Close any running recovery using this folder. {error.Message}");
        }

        try
        {
            var marker = Path.Combine(directory, Marker);
            if (!resume)
                BlueprintRecoveryCheckpoint.Write(marker, new WorkspaceIdentity(Version, profile));
            else if (BlueprintRecoveryCheckpoint.Read<WorkspaceIdentity>(marker) != new WorkspaceIdentity(Version, profile))
                throw new UserFacingException("The recovery checkpoint does not match this run.",
                    "Use the same source, keys, mappings, filters, editor and dump settings, or choose a parent folder for a new recovery.");
            return new BlueprintDumpWorkspace(directory, runLock);
        }
        catch
        {
            runLock.Dispose();
            throw;
        }
    }

    public T? ReadStage<T>(string name) where T : class
    {
        var stage = BlueprintRecoveryCheckpoint.Read<Stage<T>>(StagePath(name));
        if (stage?.Artifacts is null) return null;
        foreach (var artifact in stage.Artifacts)
        {
            if (artifact is null || ResolveOutput(artifact.Path) is not { } path) return null;
            var file = new FileInfo(path);
            if (file.Length != artifact.Length || file.LastWriteTimeUtc.Ticks != artifact.Modified)
                return null;
        }
        return stage.Value;
    }

    public void WriteStage<T>(string name, T value, IEnumerable<string> outputs) where T : class
    {
        var artifacts = outputs.Select(path =>
        {
            var fullPath = Path.GetFullPath(path);
            if (!IsChild(fullPath)) throw new IOException("A recovery output escaped its workspace.");
            var file = new FileInfo(fullPath);
            return new Artifact(Path.GetRelativePath(DirectoryPath, fullPath), file.Length, file.LastWriteTimeUtc.Ticks);
        }).ToArray();
        BlueprintRecoveryCheckpoint.Write(StagePath(name), new Stage<T>(value, artifacts));
    }

    public void Dispose() => runLock.Dispose();

    public string? ResolveOutput(string? relative)
    {
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) return null;
        try
        {
            var path = Path.GetFullPath(relative, DirectoryPath);
            return IsChild(path) && File.Exists(path) ? path : null;
        }
        catch (ArgumentException) { return null; }
    }

    private string StagePath(string name) => Path.Combine(DirectoryPath, ".checkpoints", name + ".json");

    private bool IsChild(string path)
    {
        var relative = Path.GetRelativePath(DirectoryPath, path);
        return relative is not ("." or "..") && !Path.IsPathRooted(relative) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private sealed record WorkspaceIdentity(int Version, string Profile);
    private sealed record Artifact(string Path, long Length, long Modified);
    private sealed record Stage<T>(T Value, IReadOnlyList<Artifact> Artifacts);
}
