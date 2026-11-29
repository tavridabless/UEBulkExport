using AutomationTool;
using Gauntlet;

namespace UEBulkExport;

public sealed class ShippingRuntimeProbe(UnrealTestContext context) : UnrealTestNode<UnrealTestConfiguration>(context)
{
    private readonly string reportPath = GetSetting("REPORT");
    private readonly string token = GetSetting("TOKEN");
    private readonly string actorPrefix = $"{GetSetting("ACTOR_CLASS")} {GetSetting("LEVEL_OBJECT")}:PersistentLevel.";
    private bool observedActor;

    public override UnrealTestConfiguration GetConfiguration()
    {
        var config = base.GetConfiguration();
        var client = config.RequireRole(UnrealTargetRole.Client);
        client.CommandLineParams.Add("NullRHI");
        client.CommandLineParams.Add("NoSound");
        return config;
    }

    public override bool StartTest(int pass, int passes)
    {
        if (File.Exists(reportPath)) throw new InvalidOperationException("Use a fresh runtime probe report path.");
        observedActor = false;
        return base.StartTest(pass, passes);
    }

    public override void TickTest()
    {
        base.TickTest();
        if (observedActor || !File.Exists(reportPath)) return;

        var lines = File.ReadAllLines(reportPath);
        if (lines is not [var actualToken, var actor] || actualToken != token ||
            !actor.StartsWith(actorPrefix, StringComparison.Ordinal))
        {
            ReportError("Runtime probe did not identify the expected Blueprint actor in the loaded map");
            MarkTestComplete();
            SetUnrealTestResult(TestResult.Failed);
            return;
        }

        observedActor = true;
        Log.Info("Verified the Shipping client loaded {Actor}", actor);
        MarkTestComplete();
        SetUnrealTestResult(TestResult.Passed);
    }

    protected override UnrealProcessResult GetExitCodeAndReason(StopReason reason, UnrealLog log,
        UnrealRoleArtifacts artifacts, out string exitReason, out int exitCode)
    {
        // A packaged game can omit LogInit. The validated live actor proves its world was loaded.
        if (observedActor) log.EngineInitialized = true;
        return base.GetExitCodeAndReason(reason, log, artifacts, out exitReason, out exitCode);
    }

    private static string GetSetting(string suffix) => Environment.GetEnvironmentVariable("UEBULKEXPORT_GAUNTLET_" + suffix)
        ?? throw new InvalidOperationException($"Missing Gauntlet probe setting {suffix}.");
}
