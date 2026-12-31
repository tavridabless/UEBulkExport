using UEBulkExport.Gui.Localization;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Gui.Services;

/// <summary>Source and index shared by the desktop workspaces, updated on the UI thread.</summary>
internal sealed class ActiveGameContext(Func<Options> readSource)
{
    internal string SourcePath { get; private set; } = "";
    /// <summary>Changes whenever a running scan or a selection from its index becomes stale.</summary>
    internal long Generation { get; private set; }
    internal ScanPhase Phase { get; private set; }
    internal string Error { get; private set; } = "";
    internal DiagnosticCategory Category { get; private set; }
    internal ScanResult? Index { get; private set; }

    internal string ScanStatus => Phase switch
    {
        ScanPhase.Missing => Loc.Instance["Export.Scan.Missing"],
        ScanPhase.Pending => Loc.Instance["Export.Scan.Running"],
        ScanPhase.Failed => Error,
        ScanPhase.Cancelled => Loc.Instance["Status.Cancelled"],
        _ => ""
    };

    internal event Action? Changed;

    // Export owns the editable fields. Each consumer gets its own fresh options snapshot.
    internal Options ReadSource() => readSource();

    internal void Invalidate(string sourcePath)
    {
        SourcePath = sourcePath;
        Generation++;
        Phase = ScanPhase.None;
        Error = "";
        Category = DiagnosticCategory.General;
        Index = null;
        Changed?.Invoke();
    }

    internal void SetPhase(ScanPhase phase, string error = "", DiagnosticCategory category = DiagnosticCategory.General)
    {
        category = phase switch
        {
            ScanPhase.Missing => DiagnosticCategory.Source,
            ScanPhase.Cancelled => DiagnosticCategory.Cancelled,
            _ => category
        };
        if (phase == Phase && error == Error && category == Category) return;
        Phase = phase;
        Error = error;
        Category = category;
        Index = null;
        Changed?.Invoke();
    }

    internal void Publish(long generation, ScanResult result)
    {
        if (generation != Generation) return;
        Phase = ScanPhase.Ready;
        Error = "";
        Category = DiagnosticCategory.General;
        Index = result;
        Changed?.Invoke();
    }
}
