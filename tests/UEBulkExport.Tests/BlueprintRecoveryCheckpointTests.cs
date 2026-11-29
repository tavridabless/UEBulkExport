using System.Text.Json.Nodes;
using CUE4Parse.FileProvider.Objects;

namespace UEBulkExport.Tests;

public sealed class BlueprintRecoveryCheckpointTests
{
    [Fact]
    public void Default_inspection_includes_packages_after_the_old_limit()
    {
        var files = Files(2_050);
        var report = BlueprintRecoveryCheckpoint.Scan(files, new(), default,
            (scan, file) => scan.Include(Inspect(file, ReferenceEquals(files[^1], file))), null);

        Assert.Equal(files.Length, report.PackagesInspected);
        Assert.False(report.PackageLimitReached);
        Assert.Equal(files[^1].Path, Assert.Single(report.Classes).PackagePath);

        var limited = BlueprintRecoveryCheckpoint.Scan(files, new(MaxPackages: 2_020), default,
            (scan, file) => scan.Include(Inspect(file)), null);
        Assert.Equal(2_020, limited.PackagesInspected);
        Assert.True(limited.PackageLimitReached);
    }

    [Fact]
    public void Resume_reuses_complete_batches_and_replays_the_interrupted_batch()
    {
        using var temp = new TempDir();
        using var cancellation = new CancellationTokenSource();
        var files = Files(80);
        var visited = new List<string>();

        Assert.Throws<OperationCanceledException>(() => BlueprintRecoveryCheckpoint.Scan(files, new(), cancellation.Token,
            (scan, file) =>
            {
                scan.Include(Inspect(file, ReferenceEquals(files[0], file)));
                visited.Add(file.Path);
                if (visited.Count == 47) cancellation.Cancel();
            }, temp.Path));

        Assert.NotEmpty(Directory.EnumerateFiles(temp.Path, "*.json"));
        var retried = new List<string>();
        var resumed = BlueprintRecoveryCheckpoint.Scan(files, new(), default, (scan, file) =>
        {
            retried.Add(file.Path);
            scan.Include(Inspect(file));
        }, temp.Path);

        Assert.DoesNotContain(files[0].Path, retried);
        Assert.Contains(visited[^1], retried);
        Assert.Contains(files[^1].Path, retried);
        Assert.Equal(files.Length, resumed.PackagesInspected);
        var blueprint = Assert.Single(resumed.Classes);
        Assert.Equal(42, Assert.IsType<int>(Assert.Single(blueprint.Variables).DefaultValue));
        Assert.Equal(42L, Assert.IsType<long>(Assert.Single(blueprint.InheritedDefaults).Value));
        Assert.Equal(12.5f, Assert.IsType<float>(Assert.Single(Assert.Single(blueprint.Functions).Instructions).Value));

        var batch = Directory.EnumerateFiles(temp.Path, "*.json").Order().First();
        File.WriteAllText(batch, "{");
        retried.Clear();
        var repaired = BlueprintRecoveryCheckpoint.Scan(files, new(), default, (scan, file) =>
        {
            retried.Add(file.Path);
            scan.Include(Inspect(file));
        }, temp.Path);
        Assert.Contains(files[0].Path, retried);
        Assert.DoesNotContain(files[^1].Path, retried);
        Assert.Equal(files.Length, repaired.PackagesInspected);
    }

    [Fact]
    public void Resume_refreshes_legacy_batches_with_IntPoint_signatures()
    {
        using var temp = new TempDir();
        var files = Files(64);
        BlueprintRecoveryCheckpoint.Scan(files, new(), default, (scan, file) =>
        {
            var report = Inspect(file, ReferenceEquals(files[0], file));
            if (report.Classes is [var blueprint])
            {
                var function = blueprint.Functions[0] with
                {
                    Parameters =
                    [
                        new("Point", "StructProperty", "", 1, BlueprintParameterDirection.Input, "test")
                        {
                            TypeReference = BlueprintRecovery.IntPointType
                        }
                    ]
                };
                report = report with { Classes = [blueprint with { Functions = [function] }] };
            }
            scan.Include(report);
        }, temp.Path);
        foreach (var path in Directory.EnumerateFiles(temp.Path, "*.json"))
        {
            var batch = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.True(batch.Remove("projection"));
            File.WriteAllText(path, batch.ToJsonString());
        }

        var refreshed = new List<string>();
        BlueprintRecoveryCheckpoint.Scan(files, new(), default, (scan, file) =>
        {
            refreshed.Add(file.Path);
            scan.Include(Inspect(file));
        }, temp.Path);

        Assert.Equal(files.Take(32).Select(file => file.Path), refreshed);
    }

    [Fact]
    public void Recovery_workspace_requires_matching_settings_and_intact_stage_outputs()
    {
        using var temp = new TempDir();
        string workspace;
        using (var job = BlueprintDumpWorkspace.Open(temp.Path, false, "original"))
        {
            workspace = job.DirectoryPath;
            Assert.True(BlueprintProjectRecovery.IsResumeWorkspace(workspace));
            Assert.Throws<UserFacingException>(() => BlueprintDumpWorkspace.Open(workspace, true, "original"));
            var output = Path.Combine(workspace, "asset.bin");
            File.WriteAllBytes(output, [1, 2]);
            job.WriteStage("test", new TestStage("done"), [output]);
        }

        Assert.Throws<UserFacingException>(() => BlueprintDumpWorkspace.Open(workspace, true, "changed"));
        using var resumed = BlueprintDumpWorkspace.Open(workspace, true, "original");
        Assert.Equal(new TestStage("done"), resumed.ReadStage<TestStage>("test"));
        File.WriteAllBytes(Path.Combine(workspace, "asset.bin"), [3]);
        Assert.Null(resumed.ReadStage<TestStage>("test"));
        Assert.Null(resumed.ResolveOutput("../asset.bin"));
    }

    [Fact]
    public async Task Completed_recovery_keeps_its_reports_and_rebuilds_a_missing_report_from_the_snapshot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        temp.File("Paks", "test.pak");
        var source = new Options { PaksDirectory = temp.Dir("Paks") };
        var editor = temp.File("UnrealEditor-Cmd.exe");
        var report = Inspect(new SyntheticGameFile("Game/Content/Empty.uasset"));
        var fresh = await BlueprintProjectRecovery.RecoverAsync(report, source, editor, temp.Dir("Output"));
        var resultPath = Path.Combine(fresh.OutputDirectory, "recovery-result.json");
        var original = File.GetLastWriteTimeUtc(resultPath);

        var reused = await BlueprintProjectRecovery.ResumeAsync(source, editor, fresh.OutputDirectory);
        Assert.Equal(fresh, reused);
        Assert.Equal(original, File.GetLastWriteTimeUtc(resultPath));

        var reportPath = Path.Combine(fresh.OutputDirectory, "blueprint-report.json");
        File.Delete(reportPath);
        var repaired = await BlueprintProjectRecovery.ResumeAsync(source, editor, fresh.OutputDirectory);
        Assert.Equal(fresh, repaired);
        Assert.True(File.Exists(reportPath));
    }

    private static GameFile[] Files(int count) => Enumerable.Range(0, count)
        .Select(index => new SyntheticGameFile($"Game/Content/Asset{index:D5}.uasset")).ToArray();

    private static BlueprintRecoveryReport Inspect(GameFile file, bool includeClass = false)
    {
        BlueprintRecoveryClass blueprint = new(file.Path, "Late_C", "/Game/Test/Late.Late_C", "/Script/Engine.Actor",
            [new("Number", "IntProperty", "", 1, 42, BlueprintDefaultStatus.Serialized, "test")],
            [new("Test", "/Game/Test/Late.Late_C:Test", "", BlueprintBytecodeStatus.Decoded, [],
                [new(0, "EX_FloatConst", [], null, 12.5f, null)], [], null, false, true)], null, true)
        {
            InheritedDefaults = [new("WideNumber", "Int64Property", 42L)]
        };
        return new BlueprintRecoveryReport(1, 1, 0, 0, 0, false, false, false, includeClass ? [blueprint] : [], [], 0);
    }

    private sealed record TestStage(string Value);
}
