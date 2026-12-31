using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UEBulkExport.Gui.Services;

namespace UEBulkExport.Gui.ViewModels;

public sealed record BlueprintAudioOption(AudioFormat Format, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class BlueprintViewModel
{
    internal Func<Task<(string Editor, string Output)?>> PickProjectRecoveryPathsAsync { get; set; } = PickRecoveryPathsAsync;
    internal Func<BlueprintRecoveryReport, Options, string, string, CancellationToken, Task<BlueprintProjectRecoveryResult>>
        RecoverProjectAsync { get; set; } = BlueprintProjectRecovery.RecoverAsync;
    internal Func<Task<(string Editor, string Output)?>> PickResumePathsAsync { get; set; } =
        () => PickRecoveryPathsAsync(resume: true);
    internal Func<Options, string, string, CancellationToken, Task<BlueprintProjectRecoveryResult>> ResumeProjectAsync
        { get; set; } = BlueprintProjectRecovery.ResumeAsync;

    [ObservableProperty] private BlueprintProjectRecoveryResult? _recoveryResult;
    [ObservableProperty] private BlueprintAudioOption _recoveryAudioFormat;

    public IReadOnlyList<BlueprintAudioOption> RecoveryAudioFormats { get; } =
    [
        new(AudioFormat.Wav, L["Blueprint.ProjectRecovery.Audio.Off"]),
        new(AudioFormat.Ogg, "OGG"),
        new(AudioFormat.Mp3, "MP3")
    ];

    public bool CanRecoverProject => OperatingSystem.IsWindows() && CanSave && _inspectedSource is not null;
    public bool CanResumeProject => OperatingSystem.IsWindows() && CanAnalyze;
    public bool HasRecoveryResult => RecoveryResult is not null;
    public bool HasRecoveredProject => RecoveryResult?.ProjectPath is not null;
    public bool HasRecoveryAudioErrors => RecoveryResult?.AudioErrorReport is not null;

    [RelayCommand(CanExecute = nameof(CanRecoverProject))]
    private Task RecoverProject() =>
        CanRecoverProject && _report is { } report && _inspectedSource is { } source
            ? RunRecoveryAsync(PickProjectRecoveryPathsAsync, () => source, (options, editor, output, ct) =>
                RecoverProjectAsync(report, options, editor, output, ct))
            : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanResumeProject))]
    private Task ResumeProject() => CanResumeProject
        ? RunRecoveryAsync(PickResumePathsAsync, BuildOptions, ResumeProjectAsync)
        : Task.CompletedTask;

    [RelayCommand]
    private void OpenRecoveredProject()
    {
        if (RecoveryResult?.ProjectPath is { } project) ShellHelper.OpenFile(project);
    }

    [RelayCommand]
    private void OpenRecoveryFolder()
    {
        if (RecoveryResult is { } result) ShellHelper.OpenFolder(result.OutputDirectory);
    }

    [RelayCommand]
    private void OpenRecoveryCoverage()
    {
        if (RecoveryResult is { } result)
            ShellHelper.OpenFile(Path.Combine(result.OutputDirectory, "blueprint-plan.json"));
    }

    [RelayCommand]
    private void OpenRecoveryAudioErrors()
    {
        if (RecoveryResult?.AudioErrorReport is { } report) ShellHelper.OpenFile(report);
    }

    partial void OnRecoveryResultChanged(BlueprintProjectRecoveryResult? value)
    {
        OnPropertyChanged(nameof(HasRecoveryResult));
        OnPropertyChanged(nameof(HasRecoveredProject));
        OnPropertyChanged(nameof(HasRecoveryAudioErrors));
    }

    private Options WithRecoveryOptions(Options source)
    {
        // Read the current audio tools because the user can change them in Settings after analysis.
        var exportTools = _readExportSource();
        source.AudioFormat = RecoveryAudioFormat.Format;
        source.FFmpegPath = exportTools.FFmpegPath;
        source.VgmStreamPath = exportTools.VgmStreamPath;
        source.CriHcaKeyPath = exportTools.CriHcaKeyPath;
        source.RadAudioDecoderPath = exportTools.RadAudioDecoderPath;
        source.DumpFailedAudioRaw = exportTools.DumpFailedAudioRaw;
        return source;
    }

    private async Task RunRecoveryAsync(Func<Task<(string Editor, string Output)?>> pickPaths, Func<Options> source,
        Func<Options, string, string, CancellationToken, Task<BlueprintProjectRecoveryResult>> recover)
    {
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        IsBusy = true;
        try
        {
            var paths = await pickPaths();
            cancellation.Token.ThrowIfCancellationRequested();
            if (paths is not { } selected || _disposed) return;
            RecoveryResult = null;
            Error = "";
            StatusText = L["Blueprint.ProjectRecovery.Running"];
            var options = WithRecoveryOptions(source());
            var result = await Task.Run(() => recover(options, selected.Editor, selected.Output, cancellation.Token),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
            RecoveryResult = result;
            StatusText = result.ProjectPath is not { } project
                ? L.Format("Blueprint.ProjectRecovery.CoverageOnly", result.OutputDirectory)
                : L.Format(result.HasGaps ? "Blueprint.ProjectRecovery.Partial" : "Blueprint.ProjectRecovery.Done", project);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_disposed)
            {
                StatusText = L["Blueprint.ProjectRecovery.Cancelled"];
                Log.Warn(StatusText, DiagnosticCategory.Cancelled);
            }
        }
        catch (Exception error)
        {
            if (!_disposed) ShowError(error, "Blueprint.ProjectRecovery.Error", WorkflowStep.Run);
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }

    private static Task<(string Editor, string Output)?> PickRecoveryPathsAsync() => PickRecoveryPathsAsync(resume: false);

    private static async Task<(string Editor, string Output)?> PickRecoveryPathsAsync(bool resume)
    {
        var folderKey = resume ? "Blueprint.ProjectRecovery.PickResume" : "Blueprint.ProjectRecovery.PickOutput";
        if (await DialogService.PickFolderAsync(folderKey) is not { } output) return null;
        if (resume && !BlueprintProjectRecovery.IsResumeWorkspace(output))
            throw new UserFacingException(L["Blueprint.ProjectRecovery.InvalidResume"]);
        var editor = await Task.Run(() => ConversionPathDiscovery.Find("", "", "", searchProjects: false).UnrealEditorPath);
        if (editor is null || DumpConversionService.DetectTargetVersion("", editor) != "5.8")
            editor = await DialogService.PickUnrealEditorForRecoveryAsync();
        if (editor is null) return null;
        if (!File.Exists(editor) || !Path.GetFileName(editor).Equals("UnrealEditor-Cmd.exe", StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException(L["Blueprint.ProjectRecovery.InvalidEditor"]);
        return (editor, output);
    }
}
