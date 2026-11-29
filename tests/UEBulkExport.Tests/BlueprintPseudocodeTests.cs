using Xunit;

namespace UEBulkExport.Tests;

public sealed class BlueprintPseudocodeTests
{
    [Fact]
    public void Listing_preserves_unknown_opcodes_and_distinguishes_missing_branch_targets()
    {
        var function = new BlueprintRecoveryFunction("Evaluate", "/Game/Test.BP_Test_C:Evaluate", "",
            BlueprintBytecodeStatus.Truncated, [],
            [
                new(0, "EX_JumpIfNot",
                    [new(5, "EX_True", [], null, true, null)], null, null, 8),
                new(8, "EX_Return",
                    [new(9, "EX_Example", [new(10, "EX_IntOne", [], null, 1, null)], "field", null, null)], null, null, null),
                new(14, "EX_Jump", [], null, null, 25)
            ], [], "Instruction budget exhausted.", false, true);
        var report = Report(function);
        using var output = new StringWriter();

        BlueprintPseudocode.Write(report, output, default);

        var listing = output.ToString();
        Assert.Contains("[Truncated]", listing);
        Assert.Contains("Instruction budget exhausted.", listing);
        Assert.Contains("@0000  if !(true) goto @0008", listing);
        Assert.Contains("@0008  return EX_Example(ref=\"field\", 1)", listing);
        Assert.Contains("@000E  goto @0019 [outside decoded statements]", listing);
    }

    [Fact]
    public void Cancelled_listing_keeps_previous_file()
    {
        var function = new BlueprintRecoveryFunction("NativeExample", "/Game/Test.BP_Test_C:NativeExample", "",
            BlueprintBytecodeStatus.Native, [], [], [], null, false, true);
        using var directory = new TempDir();
        var path = directory.File("kismet.txt");
        File.WriteAllText(path, "previous listing");

        Assert.Throws<OperationCanceledException>(() =>
            BlueprintPseudocode.Write(Report(function), path, new CancellationToken(true)));

        Assert.Equal("previous listing", File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!));
    }

    private static BlueprintRecoveryReport Report(BlueprintRecoveryFunction function) =>
        new(1, 1, 0, 0, 6, false, false, false,
            [new("Game/Test.uasset", "BP_Test_C", "/Game/Test.BP_Test_C", "/Script/Engine.Actor",
                [], [function], null, true)], [], 0);
}
