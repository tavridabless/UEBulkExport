using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Options;
using UEBulkExport.Gui.Converters;
using UEBulkExport.Gui.Localization;
using UEBulkExport.Gui.Services;

namespace UEBulkExport.Gui.ViewModels;

public enum RunState { Idle, Scanning, Preparing, Running, Cancelling, Done, DoneWithErrors, Failed, Cancelled }

/// <summary>Where the engine version on the form came from.</summary>
public enum EngineSource { None, Detecting, Detected, Unsupported, Manual, NotDetected }

/// <summary>What the automatic look at the source has found so far.</summary>
public enum ScanPhase { None, Missing, Pending, Ready, Failed, Cancelled }

internal enum ExportField { Source, Result, Output, Engine, Aes, Mappings, Include, Exclude, Tools }
internal enum ExportSelectionOrigin { Form, Browser, Compare }

public sealed record GameOption(EGame Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>An export mode, named after what the user gets rather than how it is produced.</summary>
public sealed record ModeOption(ExportMode Mode, string Key)
{
    public string Title => Loc.Instance[$"Mode.{Key}.Title"];
    public string Description => Loc.Instance[$"Mode.{Key}.Desc"];
    public string Details => Loc.Instance[$"Mode.{Key}.Details"];
    public string CliName => "--mode " + Mode.ToString().ToLowerInvariant();
    public override string ToString() => Title;
}

public sealed record EnumOption<T>(T Value, string Label) where T : struct, Enum
{
    public override string ToString() => Label;
}

public sealed record SummaryLine(string Label, string Value);

public sealed record EngineVersionOption(string Version)
{
    public override string ToString() => $"Unreal Engine {Version}";
}

/// <summary>
/// The Export page. Only the decisions a user must make are on the surface: the source, the
/// result, the destination. The engine version, encryption and mappings are worked out from the
/// source, and everything else waits in collapsed sections that say what state they are in.
/// </summary>
public sealed partial class ExportViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IExportService _service;
    private readonly Action<Action> _post;
    private readonly bool _autoScan;
    private readonly bool _persistPreferences;
    private readonly bool _trackPerformance;
    private bool _disposed;
    private bool _exportActive;
    private int _progressGeneration;
    private Options? _previousRun;
    private IReadOnlyList<string> _failedInputPaths = [];
    private readonly DispatcherTimer _scanTimer = new();
    private static Loc L => Loc.Instance;

    // ---------------------------------------------------------------- source

    [ObservableProperty] private string _paksPath = "";
    [ObservableProperty] private GameOption _selectedGame;
    [ObservableProperty] private string _aesText = "";
    private bool _invalidAesKey;

    [ObservableProperty] private EngineSource _engineSource;
    [ObservableProperty] private string _detectedEngine = "";
    [ObservableProperty] private bool _engineEditorOpen;
    [ObservableProperty] private bool _aesRequested;

    private bool _scanQueued;
    private bool _notifyNextScanFailure;
    /// <summary>The container folder the engine version was last detected for.</summary>
    private string? _detectedFor;
    /// <summary>The source the user picked the engine version for by hand; detection leaves it alone.</summary>
    private string? _gameChosenFor;
    private bool _settingGame;
    private string? _autoMappings;
    private bool _mappingsAmbiguous;
    private bool _hasIoStore;

    public IReadOnlyList<GameOption> Games { get; } = BuildGames();

    // ---------------------------------------------------------------- destination

    [ObservableProperty] private string _outputPath = "";
    [ObservableProperty] private ModeOption _selectedMode;
    [ObservableProperty] private string _usmapPath = "";

    public IReadOnlyList<ModeOption> Modes { get; } =
    [
        new(ExportMode.Legacy, "Legacy"),
        new(ExportMode.Full, "Full"),
        new(ExportMode.Json, "Json"),
        new(ExportMode.Raw, "Raw")
    ];

    public int MaxThreads => Math.Max(2, Environment.ProcessorCount * 2);

    public bool NeedsMappings => SelectedMode.Mode is ExportMode.Full or ExportMode.Json;

    public string ResultDescription => !IsFullMode ? SelectedMode.Description
        : SkipAssets ? L[SkipJson ? "Mode.Full.NoConversionOrJson" : "Mode.Full.PropertiesOnly"]
        : L[SkipJson ? "Mode.Full.ConvertedOnly" : "Mode.Full.Desc"];

    public string AudioFormatNote => SkipAssets ? ""
        : SkipAudioConvert ? L["Export.Audio.ConversionOff"]
        : SelectedAudioFormat.Value is AudioFormat.Mp3 or AudioFormat.Ogg ? L["Tools.FFmpeg.Hint"] : "";
    public bool IsFullMode => SelectedMode.Mode == ExportMode.Full;
    public bool IsLegacyMode => SelectedMode.Mode == ExportMode.Legacy;
    public bool IsRawMode => SelectedMode.Mode == ExportMode.Raw;

    // ---------------------------------------------------------------- options

    [ObservableProperty] private int _threads;
    [ObservableProperty] private int _maxInFlightMiB = 256;
    [ObservableProperty] private string _includeRegex = "";
    [ObservableProperty] private string _excludeRegex = "";
    private bool _invalidIncludeFilter;
    private bool _invalidExcludeFilter;
    [ObservableProperty] private bool _skipWorlds;
    [ObservableProperty] private bool _exportMaterials;
    [ObservableProperty] private bool _rawPackages;
    [ObservableProperty] private bool _skipJson;
    [ObservableProperty] private bool _skipAssets;
    [ObservableProperty] private bool _skipRawMisc;
    [ObservableProperty] private bool _skipAudioConvert;
    [ObservableProperty] private bool _dumpFailedAudioRaw;
    [ObservableProperty] private bool _allMips;
    [ObservableProperty] private bool _skipMorphs;
    [ObservableProperty] private bool _overwrite;
    [ObservableProperty] private bool _verbose;

    [ObservableProperty] private EnumOption<EMeshFormat> _meshFormat;
    [ObservableProperty] private EnumOption<EMeshFormat> _animFormat;
    [ObservableProperty] private EnumOption<ETextureFormat> _textureFormat;
    [ObservableProperty] private EnumOption<AudioFormat> _selectedAudioFormat;
    [ObservableProperty] private EnumOption<EMeshQuality> _meshQuality;
    [ObservableProperty] private EnumOption<ENaniteMeshFormat> _naniteFormat;
    [ObservableProperty] private EnumOption<ESocketFormat> _socketFormat;
    [ObservableProperty] private EnumOption<ETexturePlatform> _platform;

    public IReadOnlyList<EnumOption<EMeshFormat>> MeshFormats { get; } =
    [
        new(EMeshFormat.Gltf2, "glTF 2.0 (.glb)"),
        new(EMeshFormat.ActorX, "ActorX (.psk / .pskx)"),
        new(EMeshFormat.UEFormat, "UEFormat (.uemodel)"),
        new(EMeshFormat.USD, "USD (.usda)")
    ];

    public IReadOnlyList<EnumOption<EMeshFormat>> AnimFormats { get; } =
    [
        new(EMeshFormat.ActorX, "ActorX (.psa / .pskx)"),
        new(EMeshFormat.UEFormat, "UEFormat (.ueanim)"),
        new(EMeshFormat.USD, "USD (.usda)")
    ];

    public IReadOnlyList<EnumOption<ETextureFormat>> TextureFormats { get; } =
    [
        new(ETextureFormat.Png, "PNG"),
        new(ETextureFormat.Tga, "TGA"),
        new(ETextureFormat.Jpeg, "JPEG"),
        new(ETextureFormat.Webp, "WebP")
    ];

    public IReadOnlyList<EnumOption<AudioFormat>> AudioFormats { get; } =
    [
        new(AudioFormat.Wav, L["Opt.AudioFormat.Wav"]),
        new(AudioFormat.Ogg, "OGG"),
        new(AudioFormat.Mp3, "MP3")
    ];

    public IReadOnlyList<EnumOption<EMeshQuality>> MeshQualities { get; } =
    [
        new(EMeshQuality.Highest, L["Fmt.Quality.Highest"]),
        new(EMeshQuality.Lowest, L["Fmt.Quality.Lowest"]),
        new(EMeshQuality.All, L["Fmt.Quality.All"])
    ];

    public IReadOnlyList<EnumOption<ENaniteMeshFormat>> NaniteFormats { get; } =
    [
        new(ENaniteMeshFormat.NoNanite, L["Fmt.Nanite.Skip"]),
        new(ENaniteMeshFormat.NaniteOnly, L["Fmt.Nanite.Only"]),
        new(ENaniteMeshFormat.NaniteFirst, L["Fmt.Nanite.First"]),
        new(ENaniteMeshFormat.NaniteLast, L["Fmt.Nanite.Last"])
    ];

    public IReadOnlyList<EnumOption<ESocketFormat>> SocketFormats { get; } =
    [
        new(ESocketFormat.Bone, L["Fmt.Sockets.Bone"]),
        new(ESocketFormat.Socket, L["Fmt.Sockets.Socket"]),
        new(ESocketFormat.None, L["Fmt.Sockets.None"])
    ];

    public IReadOnlyList<EnumOption<ETexturePlatform>> Platforms { get; } =
    [
        new(ETexturePlatform.DesktopMobile, L["Fmt.Platform.Desktop"]),
        new(ETexturePlatform.XboxAndPlaystation4, "Xbox / PlayStation 4"),
        new(ETexturePlatform.Playstation5, "PlayStation 5"),
        new(ETexturePlatform.NintendoSwitch, "Nintendo Switch")
    ];

    // ---------------------------------------------------------------- tools

    [ObservableProperty] private string _retocPath = "";
    [ObservableProperty] private string _oodlePath = "";
    [ObservableProperty] private string _zlibPath = "";
    [ObservableProperty] private string _vgmStreamPath = "";
    [ObservableProperty] private string _fFmpegPath = "";
    [ObservableProperty] private string _criHcaKeyPath = "";
    [ObservableProperty] private string _radAudioDecoderPath = "";

    public string RetocDefault => ToolDefault(_settings.RetocPath);
    public string OodleDefault => ToolDefault(_settings.OodlePath);
    public string ZlibDefault => ToolDefault(_settings.ZlibPath);
    public string VgmStreamDefault => ToolDefault(_settings.VgmStreamPath);
    public string FFmpegDefault => ToolDefault(_settings.FFmpegPath);

    private static string ToolDefault(string? path) => NullIfEmpty(path) is { } value
        ? L.Format("Export.Tools.Inherited", value) : L["Common.Auto"];

    internal void RefreshToolDefaults()
    {
        OnPropertyChanged(nameof(RetocDefault));
        OnPropertyChanged(nameof(OodleDefault));
        OnPropertyChanged(nameof(ZlibDefault));
        OnPropertyChanged(nameof(VgmStreamDefault));
        OnPropertyChanged(nameof(FFmpegDefault));
        RefreshReadiness();
        RefreshCommandLine();
    }

    // ---------------------------------------------------------------- run state

    [ObservableProperty] private RunState _state = RunState.Idle;
    private DiagnosticCategory _runFailureCategory;
    [ObservableProperty] private double _progressFraction;
    [ObservableProperty] private bool _progressIndeterminate;
    [ObservableProperty] private string _progressProcessed = "";
    [ObservableProperty] private string _progressWritten = "";
    [ObservableProperty] private string _progressFailed = "";
    [ObservableProperty] private string _progressRate = "";
    [ObservableProperty] private string _progressEta = "";
    [ObservableProperty] private string _progressElapsed = "";
    [ObservableProperty] private string _progressRawBudget = "";
    [ObservableProperty] private string _errorHeadline = "";
    [ObservableProperty] private string _errorHint = "";
    [ObservableProperty] private string _summaryTitle = "";
    [ObservableProperty] private bool _outcomeWarning;
    [ObservableProperty] private string _commandLine = "";
    [ObservableProperty] private string _lastOutputDirectory = "";
    [ObservableProperty] private string _outcomeSource = "";
    [ObservableProperty] private string _outcomeDestination = "";

    /// <summary>Paths ticked in the Browser, or null to export the whole container.</summary>
    [ObservableProperty] private IReadOnlySet<string>? _selectedPaths;
    private ExportSelectionOrigin _selectionOrigin;
    private long _browserSelectionGeneration;

    public bool HasSelection => SelectedPaths is not null;
    public bool ShowSelectionCard => HasSelection || _selectionOrigin == ExportSelectionOrigin.Browser;
    public string SelectionText => SelectedPaths is { } paths
        ? L.Format("Export.Selection.Text", paths.Count) : L["Export.Selection.All"];
    public string SelectionContext => _selectionOrigin switch
    {
        ExportSelectionOrigin.Browser => L.Format("Export.Selection.Browser", PaksPath, SelectedMode.Title),
        ExportSelectionOrigin.Compare => L.Format("Export.Selection.Compare", PaksPath, SelectedMode.Title),
        _ => ""
    };
    public bool HasSelectionFilters => !string.IsNullOrEmpty(IncludeRegex) || !string.IsNullOrEmpty(ExcludeRegex);
    public string SelectionFilters => L.Format("Export.Selection.Filters",
        string.IsNullOrEmpty(IncludeRegex) ? L["Common.None"] : IncludeRegex,
        string.IsNullOrEmpty(ExcludeRegex) ? L["Common.None"] : ExcludeRegex);
    public bool HasStaleBrowserSelection => _selectionOrigin == ExportSelectionOrigin.Browser &&
        (!HasCurrentIndex || _browserSelectionGeneration != ScanGeneration);

    public ObservableCollection<SummaryLine> Summary { get; } = [];
    public ObservableCollection<RecentGame> Recent { get; } = [];

    /// <summary>Hardware load recorded while an export runs.</summary>
    public PerformanceViewModel Performance { get; } = new();

    public bool IsBusy => State is RunState.Scanning or RunState.Preparing or RunState.Running or RunState.Cancelling;
    /// <summary>A scan runs by itself and is quick; only a real run shows progress and blocks the form.</summary>
    public bool IsRunning => State is RunState.Preparing or RunState.Running or RunState.Cancelling;
    public bool CanRun => !_disposed && !IsBusy;
    public bool CanStart => CanRun && ReadinessState.Level != Readiness.Blocked;
    public bool HasPreviousRun => _previousRun is not null;
    public bool ShowPreviousRun => HasPreviousRun && !IsRunning;
    public bool CanContinuePrevious => CanRun && HasPreviousRun;
    public bool CanPrepareFailedSelection => CanRun && !IsLegacyMode && _failedInputPaths.Count > 0;
    public string FailedSelectionText => L.Format("Export.FailedSelection.Action", _failedInputPaths.Count);
    public string PreviousRunText => _previousRun is { } o
        ? L.Format("Export.Continue.Snapshot", o.Mode.ToString().ToLowerInvariant(), o.Threads,
            o.SelectedPaths?.Count.ToString("N0") ?? L["Export.Continue.All"], o.OutputDirectory,
            o.PaksDirectory, o.Game.ToString(), Format.Bytes(o.MaxInFlightBytes)) : "";
    public bool HasRawBudgetProgress => !string.IsNullOrEmpty(ProgressRawBudget);
    public bool CanCancel => State is RunState.Scanning or RunState.Running or RunState.Preparing;
    public bool HasError => !string.IsNullOrEmpty(ErrorHeadline);
    public DiagnosticCategory OutcomeCategory => State switch
    {
        RunState.Cancelled => DiagnosticCategory.Cancelled,
        _ => _runFailureCategory
    };

    internal WorkflowStep FailureStep => _runFailureCategory switch
    {
        DiagnosticCategory.Source => WorkflowStep.Source,
        DiagnosticCategory.Mappings or DiagnosticCategory.Tool => WorkflowStep.Review,
        _ => WorkflowStep.Run
    };

    public bool ShowRunError => HasError && FailureStep == WorkflowStep.Run;
    public string SourceFailureText => HasError && FailureStep == WorkflowStep.Source ? FailureText : "";
    public string ReviewFailureText => HasError && FailureStep == WorkflowStep.Review ? FailureText
        : ScanPhase == ScanPhase.Failed && ScanCategory is DiagnosticCategory.Mappings or DiagnosticCategory.Tool
            ? ScanError : "";

    private string FailureText => ErrorHint.Length == 0 ? ErrorHeadline : ErrorHeadline + Environment.NewLine + ErrorHint;
    public bool HasSummary => Summary.Count > 0;
    public bool HasOutcome => HasError || !string.IsNullOrEmpty(SummaryTitle);
    public bool ShowProgress => IsRunning;
    public bool ShowReadiness => !IsRunning;
    public bool HasRecent => Recent.Count > 0;
    public bool CanOpenOutput => !string.IsNullOrEmpty(LastOutputDirectory) && Directory.Exists(LastOutputDirectory);
    public bool HasErrorsFile => CanOpenOutput && File.Exists(Path.Combine(LastOutputDirectory, "errors.csv"));
    public bool CanOpenLog => !string.IsNullOrEmpty(LastOutputDirectory) && File.Exists(LogPath);
    public bool ShowApplicationLog => (HasError || State == RunState.DoneWithErrors) && !CanOpenLog;
    private string LogPath => Path.Combine(LastOutputDirectory, "UEBulkExport.log");

    public string StatusText => State switch
    {
        RunState.Scanning => L["Status.Scanning"],
        RunState.Preparing => L["Status.Preparing"],
        RunState.Running => L["Status.Running"],
        RunState.Cancelling => L["Status.Cancelling"],
        RunState.Done => L["Status.Done"],
        RunState.DoneWithErrors => L["Status.DoneWithErrors"],
        RunState.Failed => L["Status.Failed"],
        RunState.Cancelled => L["Status.Cancelled"],
        _ => L["Status.Idle"]
    };

    internal ActiveGameContext ActiveGame { get; }
    internal event Action<ExportField>? FocusFieldRequested;
    internal event Action? BrowserRequested;
    internal event Action? LogRequested;
    /// <summary>Raised for a completed run or an error that deserves the user's attention.</summary>
    public event Action<AppNotification>? NotificationRequested;

    /// <summary>Set by the view: copies text to the clipboard.</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    public ExportViewModel(AppSettings settings) : this(settings, new ExportService(),
        action => Dispatcher.UIThread.Post(action)) { }

    internal ExportViewModel(AppSettings settings, IExportService service, Action<Action> post,
        bool autoScan = true, bool persistPreferences = true, bool trackPerformance = true)
    {
        _settings = settings;
        _service = service;
        _post = post;
        _autoScan = autoScan;
        _persistPreferences = persistPreferences;
        _trackPerformance = trackPerformance;
        ActiveGame = new ActiveGameContext(ReadActiveSource);

        _selectedGame = Games.FirstOrDefault(g => g.Value == EGame.GAME_UE5_3) ?? Games[0];
        _selectedMode = Modes[0];
        _meshFormat = MeshFormats[0];
        _animFormat = AnimFormats[0];
        _textureFormat = TextureFormats[0];
        _selectedAudioFormat = AudioFormats[0];
        _meshQuality = MeshQualities[0];
        _naniteFormat = NaniteFormats[0];
        _socketFormat = SocketFormats[0];
        _platform = Platforms[0];
        _threads = Math.Max(1, settings.DefaultThreads);

        _scanTimer.Tick += OnScanTick;
        ActiveGame.Changed += OnActiveGameChanged;

        LoadFromSettings();

        _service.ProgressChanged += OnProgress;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        RefreshCommandLine();
    }

    public void LoadFromSettings()
    {
        if (_settings.RememberPaths)
        {
            if (Enum.TryParse<EGame>(_settings.LastGame, out var game))
                SetGame(Games.FirstOrDefault(g => g.Value == game));
            OutputPath = _settings.LastOutputPath;
            PaksPath = _settings.LastPaksPath;
        }

        Threads = Math.Max(1, _settings.DefaultThreads);
        RetocPath = OodlePath = ZlibPath = VgmStreamPath = FFmpegPath = "";
        RefreshToolDefaults();

        Recent.Clear();
        foreach (var r in _settings.Recent) Recent.Add(r);
        OnPropertyChanged(nameof(HasRecent));
    }

    private void OnScanTick(object? sender, EventArgs e)
    {
        _scanTimer.Stop();
        if (!_disposed) _ = AutoScanAsync();
    }

    private void OnLanguageChanged()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Modes));
        OnPropertyChanged(nameof(ResultDescription));
        OnPropertyChanged(nameof(AudioFormatNote));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectionContext));
        OnPropertyChanged(nameof(SelectionFilters));
        RefreshToolDefaults();
        OnPropertyChanged(nameof(PreviousRunText));
        OnPropertyChanged(nameof(FailedSelectionText));
        RefreshSampleResult();
        RefreshSourceStatus();
        RefreshSummaries();
    }

    private void OnProgress(ExportProgress progress)
    {
        if (_disposed || !_exportActive) return;
        var generation = _progressGeneration;
        _post(() =>
        {
            if (!_disposed && _exportActive && generation == _progressGeneration) ApplyProgress(progress);
        });
    }

    private void RefreshPreviousRun()
    {
        OnPropertyChanged(nameof(HasPreviousRun));
        OnPropertyChanged(nameof(ShowPreviousRun));
        OnPropertyChanged(nameof(CanContinuePrevious));
        OnPropertyChanged(nameof(PreviousRunText));
        ContinuePreviousCommand.NotifyCanExecuteChanged();
    }

    // Explicit actions, not a claimed hardware auto-tuner. File formats are left unchanged.
    [RelayCommand(CanExecute = nameof(CanRun))]
    private void UseQuietProfile() { if (!CanRun) return; Threads = 1; MaxInFlightMiB = 64; }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void UseBalancedProfile() { if (!CanRun) return; Threads = Math.Min(4, Math.Max(1, Environment.ProcessorCount)); MaxInFlightMiB = 256; }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void UseParallelProfile() { if (!CanRun) return; Threads = Math.Min(MaxThreads, Math.Max(1, Environment.ProcessorCount - 1)); MaxInFlightMiB = 512; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _progressGeneration++;
        _scanQueued = false;
        _scanTimer.Stop();
        _scanTimer.Tick -= OnScanTick;
        ActiveGame.Changed -= OnActiveGameChanged;
        _service.ProgressChanged -= OnProgress;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        _service.Cancel();
        Performance.Dispose();
        _previousRun = null;
        CopyToClipboard = null;
        FocusFieldRequested = null;
        BrowserRequested = null;
        LogRequested = null;
        NotificationRequested = null;
        RefreshReadiness();
        RefreshPreviousRun();
    }

    // ---------------------------------------------------------------- change tracking

    private static readonly HashSet<string> OptionProperties =
    [
        nameof(Threads), nameof(IncludeRegex), nameof(ExcludeRegex), nameof(SkipWorlds), nameof(ExportMaterials),
        nameof(RawPackages), nameof(SkipJson), nameof(SkipAssets), nameof(SkipRawMisc), nameof(SkipAudioConvert), nameof(DumpFailedAudioRaw),
        nameof(AllMips), nameof(SkipMorphs), nameof(Overwrite), nameof(Verbose), nameof(MeshFormat),
        nameof(AnimFormat), nameof(TextureFormat), nameof(MeshQuality), nameof(NaniteFormat), nameof(SocketFormat),
        nameof(Platform), nameof(MaxInFlightMiB), nameof(SelectedAudioFormat)
    ];

    private static readonly HashSet<string> ToolProperties =
        [nameof(RetocPath), nameof(OodlePath), nameof(ZlibPath), nameof(VgmStreamPath), nameof(FFmpegPath),
            nameof(CriHcaKeyPath), nameof(RadAudioDecoderPath)];

    /// <summary>Changes that only report on the form and never alter the command it describes.</summary>
    private static readonly HashSet<string> PresentationProperties =
    [
        nameof(CommandLine), nameof(State), nameof(ScanPhase), nameof(ScanError), nameof(ContainerCount),
        nameof(EntryCount), nameof(LockedCount), nameof(EngineSource), nameof(DetectedEngine),
        nameof(EngineEditorOpen), nameof(AesRequested), nameof(ProgressFraction), nameof(ProgressIndeterminate),
        nameof(ProgressProcessed), nameof(ProgressWritten), nameof(ProgressFailed), nameof(ProgressRate),
        nameof(ProgressEta), nameof(ProgressElapsed), nameof(ErrorHeadline), nameof(ErrorHint),
        nameof(SummaryTitle), nameof(LastOutputDirectory), nameof(ProgressRawBudget),
        nameof(HasRawBudgetProgress), nameof(HasPreviousRun), nameof(ShowPreviousRun), nameof(CanContinuePrevious),
        nameof(PreviousRunText), nameof(CanPrepareFailedSelection), nameof(FailedSelectionText),
        nameof(CanSample), nameof(HasSample), nameof(SampleStatus), nameof(SampleCoverage), nameof(SampleCoverageRows), nameof(SampleRows),
        nameof(SampleError), nameof(SelectedSampleType), nameof(SamplesPerType),
        nameof(CanSwitchToRaw), nameof(ResultDescription), nameof(AudioFormatNote), nameof(OutcomeSource), nameof(OutcomeDestination),
        nameof(OutcomeWarning), nameof(OutcomeCategory), nameof(SourceFailureText), nameof(ReviewFailureText),
        nameof(ShowRunError), nameof(ScanCategory), nameof(SourceScanText), nameof(SourceStepError), nameof(ResultStepError), nameof(OutputStepError), nameof(AdvancedStepError),
        nameof(ShowSelectionCard), nameof(SelectionContext), nameof(SelectionFilters), nameof(HasSelectionFilters),
        nameof(HasStaleBrowserSelection), nameof(HasCurrentIndex), nameof(HasOutcome), nameof(ShowApplicationLog),
        nameof(RetocDefault), nameof(OodleDefault), nameof(ZlibDefault), nameof(VgmStreamDefault), nameof(FFmpegDefault)
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        var name = e.PropertyName ?? "";

        switch (name)
        {
            case nameof(State):
                OnPropertyChanged(nameof(OutcomeCategory));
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(CanRun));
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(ShowReadiness));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ShowApplicationLog));
                RefreshPreviousRun();
                RefreshFailedSelection();
                RefreshReadiness();
                CancelCommand.NotifyCanExecuteChanged();
                RescanCommand.NotifyCanExecuteChanged();
                UseQuietProfileCommand.NotifyCanExecuteChanged();
                UseBalancedProfileCommand.NotifyCanExecuteChanged();
                UseParallelProfileCommand.NotifyCanExecuteChanged();
                break;

            case nameof(PaksPath):
                ClearInlineDiagnostic();
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(UsmapPath):
                ClearInlineDiagnostic(DiagnosticCategory.Mappings);
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(AesText):
            case nameof(SelectedGame):
                ClearInlineDiagnostic(DiagnosticCategory.Source);
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(OutputPath):
            case nameof(AesRequested):
            case nameof(EngineSource):
            case nameof(DetectedEngine):
            case nameof(EngineEditorOpen):
            case nameof(SelectedPaths):
            case nameof(IncludeRegex):
            case nameof(ExcludeRegex):
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(ScanPhase):
                OnPropertyChanged(nameof(HasCurrentIndex));
                OnPropertyChanged(nameof(HasStaleBrowserSelection));
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(SelectedMode):
                OnPropertyChanged(nameof(NeedsMappings));
                OnPropertyChanged(nameof(IsFullMode));
                OnPropertyChanged(nameof(IsLegacyMode));
                OnPropertyChanged(nameof(IsRawMode));
                RefreshFailedSelection();
                RefreshSourceStatus();
                RefreshReadiness();
                break;

            case nameof(ErrorHeadline):
                RefreshDiagnosticDetails();
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(HasOutcome));
                OnPropertyChanged(nameof(ShowApplicationLog));
                break;
            case nameof(ErrorHint):
                RefreshDiagnosticDetails();
                break;

            case nameof(SummaryTitle):
                OnPropertyChanged(nameof(HasOutcome));
                break;
            case nameof(ProgressRawBudget):
                OnPropertyChanged(nameof(HasRawBudgetProgress));
                break;

            case nameof(LastOutputDirectory):
                OnPropertyChanged(nameof(CanOpenOutput));
                OnPropertyChanged(nameof(HasErrorsFile));
                OnPropertyChanged(nameof(CanOpenLog));
                OnPropertyChanged(nameof(ShowApplicationLog));
                break;
        }

        if (name == nameof(SelectedPaths))
        {
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectionText));
        }
        if (name is nameof(PaksPath) or nameof(SelectedMode))
            OnPropertyChanged(nameof(SelectionContext));
        if (name is nameof(IncludeRegex) or nameof(ExcludeRegex))
        {
            OnPropertyChanged(nameof(SelectionFilters));
            OnPropertyChanged(nameof(HasSelectionFilters));
        }

        if (name is nameof(State) or nameof(SelectedMode) or nameof(SkipAssets) or nameof(PaksPath))
            RefreshSampleAvailability();
        if (name is nameof(SelectedMode) or nameof(SkipAssets) or nameof(SkipJson))
            OnPropertyChanged(nameof(ResultDescription));
        if (name is nameof(SkipAssets) or nameof(SkipAudioConvert) or nameof(SelectedAudioFormat))
            OnPropertyChanged(nameof(AudioFormatNote));
        if (ToolProperties.Contains(name)) ClearInlineDiagnostic(DiagnosticCategory.Tool);
        if (OptionProperties.Contains(name) || ToolProperties.Contains(name)) RefreshSummaries();
        if (name == nameof(Overwrite) || ToolProperties.Contains(name)) RefreshReadiness();
        if (!PresentationProperties.Contains(name)) RefreshCommandLine();
    }

    // ---------------------------------------------------------------- automatic source check

    private bool SourceExists
    {
        get
        {
            var path = PaksPath.Trim().Trim('"');
            return path.Length > 0 && (Directory.Exists(path) || File.Exists(path));
        }
    }

    partial void OnPaksPathChanged(string value)
    {
        InvalidateScan();
        SetSelection(null);
        _sampleResult = null;
        SampleError = "";
        RefreshSampleResult();
        _failedInputPaths = [];
        RefreshFailedSelection();
        _detectedFor = null;
        _autoMappings = null;
        _mappingsAmbiguous = false;
        _hasIoStore = false;
        AesRequested = false;
        EngineEditorOpen = false;
        if (!string.Equals(_gameChosenFor, value.Trim(), StringComparison.OrdinalIgnoreCase)) _gameChosenFor = null;
        EngineSource = _gameChosenFor is not null ? EngineSource.Manual : EngineSource.None;
        QueueScan(TimeSpan.FromMilliseconds(500));
    }

    partial void OnSelectedGameChanged(GameOption value)
    {
        if (_settingGame) return;

        // The user chose the version: it stands for this source until the source changes.
        _gameChosenFor = PaksPath.Trim();
        if (EngineSource != EngineSource.None) EngineSource = EngineSource.Manual;
        ScheduleScan(TimeSpan.FromMilliseconds(300));
    }

    partial void OnAesTextChanged(string value)
    {
        _invalidAesKey = !Cli.AreAesKeysValid(ReadAesKeys());
        if (LockedCount > 0) AesRequested = true;
        ScheduleScan(TimeSpan.FromMilliseconds(1200));
    }

    partial void OnUsmapPathChanged(string value) => ScheduleScan(TimeSpan.FromMilliseconds(500));
    partial void OnPlatformChanged(EnumOption<ETexturePlatform> value) => ScheduleScan(TimeSpan.FromMilliseconds(300));

    private void SetGame(GameOption? game)
    {
        if (game is null) return;
        _settingGame = true;
        try { SelectedGame = game; }
        finally { _settingGame = false; }
    }

    private Options ReadActiveSource()
    {
        var source = ToOptions();
        if (ActiveGame.Index is not null) source.UsmapPath ??= _autoMappings;
        return source;
    }

    private void OnActiveGameChanged()
    {
        OnPropertyChanged(nameof(ContainerCount));
        OnPropertyChanged(nameof(LockedCount));
        OnPropertyChanged(nameof(EntryCount));
        OnPropertyChanged(nameof(ScanError));
        OnPropertyChanged(nameof(ScanCategory));
        OnPropertyChanged(nameof(SourceScanText));
        RefreshDiagnosticDetails();
        OnPropertyChanged(nameof(ScanPhase));
    }

    private void InvalidateScan()
    {
        if (_disposed) return;
        ActiveGame.Invalidate(PaksPath.Trim());
        if (State == RunState.Scanning) _service.Cancel();
    }

    private void ScheduleScan(TimeSpan delay)
    {
        InvalidateScan();
        QueueScan(delay);
    }

    private void QueueScan(TimeSpan delay)
    {
        if (_disposed) return;
        _scanTimer.Stop();

        if (!_autoScan)
        {
            ActiveGame.SetPhase(ScanPhase.None);
            return;
        }

        if (string.IsNullOrWhiteSpace(PaksPath))
        {
            ActiveGame.SetPhase(ScanPhase.None);
            return;
        }

        if (!SourceExists)
        {
            ActiveGame.SetPhase(ScanPhase.Missing);
            return;
        }

        ActiveGame.SetPhase(ScanPhase.Pending);
        _scanTimer.Interval = delay;
        _scanTimer.Start();
    }

    /// <summary>
    /// Resolves the container folder, reads the engine version from the game, looks for mappings and
    /// mounts the containers, so the user sees what they pointed at before deciding anything.
    /// </summary>
    internal async Task AutoScanAsync()
    {
        if (_disposed || !SourceExists) return;
        if (IsBusy)
        {
            _scanQueued = true;
            return;
        }

        if (HasCurrentIndex) InvalidateScan();
        var generation = ActiveGame.Generation;
        var notifyFailure = _notifyNextScanFailure;
        _notifyNextScanFailure = false;
        var paks = PaksPath.Trim().Trim('"');
        var output = NullIfEmpty(OutputPath);
        ActiveGame.SetPhase(ScanPhase.Pending);
        RunState? previous = null;

        try
        {
            var resolved = await Task.Run(() => Discovery.ResolvePaksDirectory(paks));
            if (!IsCurrentScan(generation)) return;

            if (!string.Equals(_detectedFor, resolved, StringComparison.OrdinalIgnoreCase))
            {
                if (_gameChosenFor is null)
                {
                    EngineSource = EngineSource.Detecting;
                    var version = await Task.Run(() => EngineDetection.DetectFromContainers(resolved));
                    if (!IsCurrentScan(generation)) return;
                    ApplyDetectedEngine(version);
                }
                _detectedFor = resolved;
            }

            var hasIoStore = await Task.Run(() => Discovery.HasIoStoreContainers(resolved));
            if (!IsCurrentScan(generation)) return;

            string? mappings;
            var mappingsAmbiguous = false;
            try
            {
                mappings = await Task.Run(() => Discovery.FindMappings(resolved, output));
            }
            catch (UserFacingException)
            {
                mappings = null;
                mappingsAmbiguous = true;
            }

            if (!IsCurrentScan(generation)) return;
            _hasIoStore = hasIoStore;
            _autoMappings = mappings;
            _mappingsAmbiguous = mappingsAmbiguous;
            if (IsBusy)
            {
                _scanQueued = true;
                return;
            }

            previous = State;
            State = RunState.Scanning;
            if (!IsCurrentScan(generation)) return;
            var result = await _service.ScanAsync(BuildOptions(includeSelection: false));
            if (!IsCurrentScan(generation)) return;
            if (State == RunState.Cancelling)
            {
                ShowScanCancelled();
                return;
            }

            ActiveGame.Publish(generation, result);
        }
        catch (OperationCanceledException) when (State == RunState.Cancelling)
        {
            if (IsCurrentScan(generation)) ShowScanCancelled();
        }
        catch (Exception e)
        {
            if (IsCurrentScan(generation))
            {
                if (e is UserFacingException known)
                {
                    known.ClassifyIfUnspecified(DiagnosticCategory.Source);
                    ActiveGame.SetPhase(ScanPhase.Failed, known.Headline, known.Category);
                    Log.Problem(known);
                }
                else
                {
                    ActiveGame.SetPhase(ScanPhase.Failed, e.Message, DiagnosticCategory.Source);
                    Log.Error(e.ToString(), DiagnosticCategory.Source);
                }
                if (notifyFailure) Notify("Notification.Scan.Failed.Title",
                    e is UserFacingException user ? user.Headline : e.Message,
                    AppNotificationSeverity.Error);
            }
        }
        finally
        {
            if (!_disposed && previous is { } previousState)
            {
                // A background scan shouldn't replace the last completed export's status.
                State = previousState is RunState.Done or RunState.DoneWithErrors or RunState.Failed or RunState.Cancelled
                    ? previousState
                    : RunState.Idle;
                RunQueuedScan();
            }
        }
    }

    private void ShowScanCancelled()
    {
        ActiveGame.SetPhase(ScanPhase.Cancelled);
        Log.Warn(L["Status.Cancelled"], DiagnosticCategory.Cancelled);
    }

    private bool IsCurrentScan(long generation) => !_disposed && generation == ActiveGame.Generation;

    private void ApplyDetectedEngine(string? version)
    {
        DetectedEngine = version ?? "";
        if (version is null)
        {
            EngineSource = EngineSource.NotDetected;
            return;
        }

        var match = Games.FirstOrDefault(g => g.Label == $"Unreal Engine {version}");
        if (match is null)
        {
            EngineSource = EngineSource.Unsupported;
            return;
        }

        SetGame(match);
        EngineSource = EngineSource.Detected;
    }

    /// <summary>A run that had to wait for the form to settle; checked once it is over.</summary>
    private void RunQueuedScan()
    {
        if (_disposed || !_scanQueued) return;
        _scanQueued = false;
        QueueScan(TimeSpan.FromMilliseconds(100));
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void Rescan()
    {
        _detectedFor = null;
        _notifyNextScanFailure = true;
        ScheduleScan(TimeSpan.Zero);
    }

    [RelayCommand]
    private void ToggleEngineEditor()
    {
        if (EngineEditorOpen) EngineEditorOpen = false;
        else FocusField(ExportField.Engine);
    }

    [RelayCommand]
    private void AddAesKey() => FocusField(ExportField.Aes);

    [RelayCommand]
    private void OpenBrowser() => BrowserRequested?.Invoke();

    internal void FocusField(ExportField field)
    {
        if (field == ExportField.Aes) AesRequested = true;
        if (field == ExportField.Engine) EngineEditorOpen = true;
        FocusFieldRequested?.Invoke(field);
    }

    [RelayCommand]
    private void OpenMappingsGuide() =>
        ShellHelper.OpenUrl(Loc.Instance.Language == "ru" ? AboutViewModel.MappingsUrlRu : AboutViewModel.MappingsUrl);

    // ---------------------------------------------------------------- what the form shows about the source

    public ScanPhase ScanPhase => ActiveGame.Phase;
    public string ScanError => ActiveGame.Error;
    public DiagnosticCategory ScanCategory => ActiveGame.Category;
    public string SourceScanText => ScanPhase == ScanPhase.Failed && ScanCategory is DiagnosticCategory.Mappings or DiagnosticCategory.Tool
        ? L["Diagnostic.Export.CheckReview"] : ScanText;
    public int ContainerCount => (ActiveGame.Index?.Containers.Count ?? 0) - LockedCount;
    public int LockedCount => ActiveGame.Index?.Containers.Count(container => container.IsLocked) ?? 0;
    public int EntryCount => ActiveGame.Index?.Files.Count ?? 0;
    public bool HasSource => ActiveGame.SourcePath.Length > 0;
    public bool HasCurrentIndex => ActiveGame.Index is not null;
    internal long ScanGeneration => ActiveGame.Generation;

    public string EngineText => EngineSource switch
    {
        EngineSource.Detecting => L["Export.Engine.Detecting"],
        EngineSource.Detected => L.Format("Export.Engine.Detected", SelectedGame.Label),
        EngineSource.Unsupported => L.Format("Export.Engine.Unsupported", DetectedEngine),
        EngineSource.Manual => L.Format("Export.Engine.Manual", SelectedGame.Label),
        EngineSource.NotDetected => L["Export.Engine.NotDetected"],
        _ => L.Format("Export.Engine.Manual", SelectedGame.Label)
    };

    public bool ShowEngineLine => HasSource && ScanPhase != ScanPhase.Missing;
    public bool EngineNeedsAttention => EngineSource is EngineSource.Unsupported or EngineSource.NotDetected;
    public bool ShowEngineSelector => EngineEditorOpen || EngineNeedsAttention;

    public string ScanText => ScanPhase == ScanPhase.Ready
        ? L.Format("Export.Scan.Result", ContainerCount + LockedCount, EntryCount,
            LockedCount > 0 ? L.Format("Export.Scan.Locked", LockedCount) : L["Export.Scan.NoneLocked"])
        : ActiveGame.ScanStatus;

    public bool ShowScanLine => ScanPhase != ScanPhase.None;
    public bool ScanIsProblem => ScanPhase is ScanPhase.Missing or ScanPhase.Failed;
    public bool ScanIsWarning => ScanPhase == ScanPhase.Cancelled || (ScanPhase == ScanPhase.Ready && LockedCount > 0);
    public bool ScanIsNormal => !ScanIsProblem && !ScanIsWarning;
    public bool CanRescan => ScanPhase is ScanPhase.Ready or ScanPhase.Failed or ScanPhase.Cancelled;

    /// <summary>AES keys are asked for only when the source turned out to be encrypted, or on request.</summary>
    public bool ShowAes => LockedCount > 0 || AesRequested || !string.IsNullOrWhiteSpace(AesText);
    /// <summary>Offered while encryption is unknown; a read that found none needs no key.</summary>
    public bool CanAddAesKey => !ShowAes && HasSource && ScanPhase != ScanPhase.Ready;
    public string AesPrompt => LockedCount > 0 ? L.Format("Export.Aes.Required", LockedCount) : "";
    public bool HasAesPrompt => LockedCount > 0;

    private bool IsUE5 => SelectedGame.Value >= EGame.GAME_UE5_0;

    public string MappingsText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(UsmapPath))
                return File.Exists(UsmapPath.Trim())
                    ? L.Format("Export.Usmap.Using", Path.GetFileName(UsmapPath.Trim()))
                    : L["Export.Usmap.NotFound"];
            if (_autoMappings is not null) return L.Format("Export.Usmap.Found", Path.GetFileName(_autoMappings));
            if (_mappingsAmbiguous) return L["Export.Usmap.Ambiguous"];
            return IsUE5 ? L["Export.Usmap.Missing"] : L["Export.Usmap.Optional"];
        }
    }

    private bool MappingsProblem =>
        NeedsMappings && (
            (!string.IsNullOrWhiteSpace(UsmapPath) && !File.Exists(UsmapPath.Trim())) ||
            (string.IsNullOrWhiteSpace(UsmapPath) && _autoMappings is null && (_mappingsAmbiguous || IsUE5)));

    public bool MappingsPathInvalid => !string.IsNullOrWhiteSpace(UsmapPath) && !File.Exists(UsmapPath.Trim());
    public bool ShowMappings => NeedsMappings || MappingsPathInvalid;
    public bool MappingsIsWarning => MappingsProblem && !MappingsPathInvalid;
    public bool MappingsIsNormal => !MappingsProblem && !MappingsPathInvalid;

    public string OverwriteWarning => L["Export.Out.OverwriteWarning"];

    /// <summary>retoc converts an IoStore container whole, so filters cannot apply there.</summary>
    public bool ShowFilterIoStoreWarning => IsLegacyMode && _hasIoStore;

    private void RefreshSourceStatus()
    {
        foreach (var property in new[]
                 {
                     nameof(HasSource), nameof(EngineText), nameof(ShowEngineLine), nameof(EngineNeedsAttention),
                     nameof(ShowEngineSelector), nameof(ScanText), nameof(ShowScanLine), nameof(ScanIsProblem),
                     nameof(ScanIsWarning), nameof(ScanIsNormal), nameof(CanRescan), nameof(ShowAes),
                     nameof(CanAddAesKey), nameof(AesPrompt), nameof(HasAesPrompt), nameof(MappingsText),
                     nameof(MappingsIsWarning), nameof(MappingsIsNormal), nameof(MappingsPathInvalid),
                     nameof(ShowMappings), nameof(ShowFilterIoStoreWarning)
                 })
            OnPropertyChanged(property);
    }

    // ---------------------------------------------------------------- collapsed sections

    /// <summary>How many export options differ from their defaults.</summary>
    private int ChangedOptionCount =>
        new[]
        {
            Threads != Math.Max(1, _settings.DefaultThreads),
            MaxInFlightMiB != 256,
            !string.IsNullOrWhiteSpace(IncludeRegex), !string.IsNullOrWhiteSpace(ExcludeRegex),
            SkipWorlds, ExportMaterials, RawPackages, SkipJson, SkipAssets, SkipRawMisc, SkipAudioConvert, DumpFailedAudioRaw,
            AllMips, SkipMorphs, Overwrite, Verbose,
            MeshFormat != MeshFormats[0], AnimFormat != AnimFormats[0], TextureFormat != TextureFormats[0],
            MeshQuality != MeshQualities[0], NaniteFormat != NaniteFormats[0], SocketFormat != SocketFormats[0],
            Platform != Platforms[0], SelectedAudioFormat != AudioFormats[0]
        }.Count(changed => changed);

    public string OptionsSummary => ChangedOptionCount is var n and > 0
        ? L.Format("Export.Options.Changed", n)
        : L["Export.Options.Defaults"];

    public bool OptionsChanged => ChangedOptionCount > 0;

    public string ToolsSummary =>
        new[] { RetocPath, OodlePath, ZlibPath, VgmStreamPath, FFmpegPath, CriHcaKeyPath, RadAudioDecoderPath }
            .Count(p => !string.IsNullOrWhiteSpace(p)) is var n and > 0
            ? L.Format("Export.Tools.Custom", n)
            : L["Export.Tools.Automatic"];

    private void RefreshSummaries()
    {
        OnPropertyChanged(nameof(OptionsSummary));
        OnPropertyChanged(nameof(OptionsChanged));
        OnPropertyChanged(nameof(ToolsSummary));
    }

    // ---------------------------------------------------------------- readiness

    /// <summary>What stands between the form and a run, most important first.</summary>
    public (Readiness Level, string Text) ReadinessState
    {
        get
        {
            var details = ReadinessDetails;
            return (details.Level, details.Text);
        }
    }

    public string SourceStepError => !HasSource ? L["Export.Ready.NoSource"]
        : _invalidAesKey ? L["Workflow.Aes.Invalid"]
        : ModeIssue == LegacyIoStoreIssue.MultipleKeys ? L["Export.Ready.IoStoreKeys"] : "";

    public string ResultStepError => HasStaleBrowserSelection ? L["Export.Ready.StaleSelection"]
        : SelectedPaths is { Count: 0 } ? L["Export.Ready.EmptySelection"]
        : ModeIssue == LegacyIoStoreIssue.FilteredSelection ? L["Export.Ready.IoStoreSelection"] : "";

    public string AdvancedStepError => AdvancedProblem.Text;

    private (string Text, ExportField Field) AdvancedProblem
    {
        get
        {
            if (_invalidIncludeFilter) return (L.Format("Export.Step.BadFilter", L["Export.Include"]), ExportField.Include);
            if (_invalidExcludeFilter) return (L.Format("Export.Step.BadFilter", L["Export.Exclude"]), ExportField.Exclude);

            var options = ToToolchainOptions();
            (string? Path, string Label)[] tools =
            [
                (options.RetocPath, "Tools.Retoc"), (options.OodlePath, "Tools.Oodle"),
                (options.ZlibPath, "Tools.Zlib"), (options.VgmStreamPath, "Tools.Vgmstream"),
                (options.FFmpegPath, "Tools.FFmpeg"), (options.RadAudioDecoderPath, "Tools.RadAudioDecoder"),
                (options.CriHcaKeyPath, "Tools.CriHcaKey")
            ];
            foreach (var (path, label) in tools)
                if (path is not null && !File.Exists(path))
                    return (L.Format("Export.Step.MissingTool", L[label]), ExportField.Tools);
            return ("", ExportField.Tools);
        }
    }

    partial void OnIncludeRegexChanged(string value) => _invalidIncludeFilter = IsInvalidFilter(value, "--include");
    partial void OnExcludeRegexChanged(string value) => _invalidExcludeFilter = IsInvalidFilter(value, "--exclude");

    private static bool IsInvalidFilter(string value, string option)
    {
        try { _ = Cli.CompileFilter(value, option); }
        catch (UserFacingException) { return true; }
        return false;
    }

    public string OutputStepError
    {
        get
        {
            if (string.IsNullOrWhiteSpace(OutputPath)) return L["Export.Ready.NoOutput"];
            try
            {
                var path = Path.GetFullPath(OutputPath.Trim());
                var root = Path.GetPathRoot(path)!;
                var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var invalid = Path.GetInvalidFileNameChars();
                if (parts.Any(part => part.IndexOfAny(invalid) >= 0)) return L["Export.Out.InvalidPath"];
                if (File.Exists(path) || File.Exists(Path.GetDirectoryName(path))) return L["Export.Out.IsFile"];
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
            {
                return L["Export.Out.InvalidPath"];
            }

            return "";
        }
    }

    private (Readiness Level, string Text, ExportField? Field) ReadinessDetails
    {
        get
        {
            if (!HasSource) return (Readiness.Blocked, SourceStepError, ExportField.Source);
            if (ScanPhase == ScanPhase.Missing) return (Readiness.Blocked, L["Export.Scan.Missing"], ExportField.Source);
            if (OutputStepError is { Length: > 0 } output) return (Readiness.Blocked, output, ExportField.Output);
            if (ResultStepError is { Length: > 0 } result) return (Readiness.Blocked, result, ExportField.Result);
            if (SourceStepError is { Length: > 0 } source) return (Readiness.Blocked, source, ExportField.Aes);
            if (MappingsPathInvalid) return (Readiness.Blocked, MappingsText, ExportField.Mappings);
            if (AdvancedProblem is ({ Length: > 0 } advanced, var advancedField))
                return (Readiness.Blocked, advanced, advancedField);
            if (ScanPhase == ScanPhase.Pending) return (Readiness.Warning, L["Export.Scan.Running"], null);
            if (ScanPhase == ScanPhase.Failed) return (Readiness.Warning, L.Format("Export.Ready.ScanFailed", ScanError), null);
            if (LockedCount > 0) return (Readiness.Warning, L.Format("Export.Ready.Locked", LockedCount), ExportField.Aes);
            if (EngineNeedsAttention) return (Readiness.Warning, L["Export.Ready.Engine"], ExportField.Engine);
            if (IsLegacyMode && _hasIoStore && !Retoc.SupportsEngine(SelectedGame.Value.ToString()))
                return (Readiness.Warning, L.Format("Export.Ready.RetocAutoDetect", SelectedGame.Label), ExportField.Engine);
            if (MappingsProblem) return (Readiness.Warning, L["Export.Ready.Mappings"], ExportField.Mappings);
            if (Overwrite) return (Readiness.Warning, OverwriteWarning, null);
            if (SelectedPaths is { } selected) return (Readiness.Ready, L.Format("Export.Ready.Selection", selected.Count), null);
            return ScanPhase == ScanPhase.Ready
                ? (Readiness.Ready, L.Format("Export.Ready.Entries", EntryCount), null)
                : (Readiness.Ready, L["Export.Ready.Ok"], null);
        }
    }

    public string ReadinessText => ReadinessState.Text;
    public bool IsReadinessBlocked => ReadinessState.Level == Readiness.Blocked;
    public bool IsReadinessWarning => ReadinessState.Level == Readiness.Warning;
    public bool IsReadinessOk => ReadinessState.Level == Readiness.Ready;
    public bool HasReadinessField => ReadinessDetails.Field is not null;

    [RelayCommand]
    private void FocusReadinessField()
    {
        if (ReadinessDetails.Field is { } field) FocusField(field);
    }
    private LegacyIoStoreIssue ModeIssue => Cli.CheckLegacyIoStore(SelectedMode.Mode, _hasIoStore,
        SelectedPaths is not null || !string.IsNullOrEmpty(IncludeRegex) || !string.IsNullOrEmpty(ExcludeRegex),
        IsLegacyMode && _hasIoStore ? ReadAesKeys().Count : 0);
    public bool CanSwitchToRaw => CanRun && ModeIssue != LegacyIoStoreIssue.None;

    [RelayCommand(CanExecute = nameof(CanSwitchToRaw))]
    private void SwitchToRaw() => SelectedMode = Modes.First(mode => mode.Mode == ExportMode.Raw);

    private void RefreshReadiness()
    {
        OnPropertyChanged(nameof(ReadinessText));
        OnPropertyChanged(nameof(IsReadinessBlocked));
        OnPropertyChanged(nameof(IsReadinessWarning));
        OnPropertyChanged(nameof(IsReadinessOk));
        OnPropertyChanged(nameof(HasReadinessField));
        OnPropertyChanged(nameof(SourceStepError));
        OnPropertyChanged(nameof(ResultStepError));
        OnPropertyChanged(nameof(OutputStepError));
        OnPropertyChanged(nameof(AdvancedStepError));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanSwitchToRaw));
        SwitchToRawCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        DryRunCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- options <-> form

    public Options ToOptions() => BuildOptions(includeSelection: true);

    internal Options ToToolchainOptions() => BuildOptions(includeSelection: false, includeKeys: false);

    private Options BuildOptions(bool includeSelection, bool includeKeys = true) => new()
    {
        PaksDirectory = PaksPath.Trim(),
        OutputDirectory = OutputPath.Trim(),
        UsmapPath = NullIfEmpty(UsmapPath),
        Game = SelectedGame.Value,
        Mode = SelectedMode.Mode,
        AesKeys = includeKeys ? ReadAesKeys() : [],
        Threads = Math.Max(1, Threads),
        MaxInFlightBytes = checked((long)Math.Max(0, MaxInFlightMiB) * 1024 * 1024),
        IncludeRegex = string.IsNullOrEmpty(IncludeRegex) ? null : IncludeRegex,
        ExcludeRegex = string.IsNullOrEmpty(ExcludeRegex) ? null : ExcludeRegex,
        SelectedPaths = includeSelection ? SelectedPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
        PathsFile = SelectedPaths is null || string.IsNullOrWhiteSpace(OutputPath) ? null : SelectionFilePath,
        ExportWorlds = !SkipWorlds,
        ExportMaterials = ExportMaterials,
        WriteRawPackages = RawPackages,
        WriteJson = !SkipJson,
        WriteAssets = !SkipAssets,
        WriteRawMisc = !SkipRawMisc,
        ConvertAudio = !SkipAudioConvert,
        AudioFormat = SelectedAudioFormat.Value,
        DumpFailedAudioRaw = DumpFailedAudioRaw,
        ExportAllTextureMips = AllMips,
        ExportMorphTargets = !SkipMorphs,
        Resume = !Overwrite,
        Verbose = Verbose,
        MeshFormat = MeshFormat.Value,
        AnimFormatOverride = AnimFormat.Value == EMeshFormat.ActorX && MeshFormat.Value == EMeshFormat.Gltf2 ? null : AnimFormat.Value,
        TextureFormat = TextureFormat.Value,
        MeshQuality = MeshQuality.Value,
        NaniteMeshFormat = NaniteFormat.Value,
        SocketFormat = SocketFormat.Value,
        Platform = Platform.Value,
        RetocPath = NullIfEmpty(RetocPath) ?? NullIfEmpty(_settings.RetocPath),
        OodlePath = NullIfEmpty(OodlePath) ?? NullIfEmpty(_settings.OodlePath),
        ZlibPath = NullIfEmpty(ZlibPath) ?? NullIfEmpty(_settings.ZlibPath),
        VgmStreamPath = NullIfEmpty(VgmStreamPath) ?? NullIfEmpty(_settings.VgmStreamPath),
        FFmpegPath = NullIfEmpty(FFmpegPath) ?? NullIfEmpty(_settings.FFmpegPath),
        CriHcaKeyPath = NullIfEmpty(CriHcaKeyPath),
        RadAudioDecoderPath = NullIfEmpty(RadAudioDecoderPath)
    };

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private List<string> ReadAesKeys() =>
        AesText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void RefreshCommandLine()
    {
        try
        {
            CommandLine = Cli.FormatCommand(BuildOptions(includeSelection: false, includeKeys: false));
        }
        catch (ArgumentException) { CommandLine = ""; }
    }

    private string SelectionFilePath => Path.Combine(OutputPath.Trim(), "_selection.txt");

    public void SetSelection(IReadOnlySet<string>? paths) => SetSelection(paths, ExportSelectionOrigin.Form);

    internal bool PrepareBrowserExport(IReadOnlySet<string>? paths)
    {
        if (!CanRun || !HasCurrentIndex || EntryCount == 0 || paths is { Count: 0 }) return false;
        _browserSelectionGeneration = ScanGeneration;
        SetSelection(paths, ExportSelectionOrigin.Browser);
        return true;
    }

    private void SetSelection(IReadOnlySet<string>? paths, ExportSelectionOrigin origin)
    {
        _selectionOrigin = origin;
        SelectedPaths = paths?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(ShowSelectionCard));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectionContext));
        OnPropertyChanged(nameof(HasStaleBrowserSelection));
        RefreshReadiness();
    }

    internal bool PrepareComparedExport(CompareResult result, CompareSource source, IReadOnlySet<string> paths)
    {
        if (!CanRun || !result.CanExportAfter || paths.Count == 0) return false;
        var game = Games.FirstOrDefault(option => option.Value == result.AfterGame);
        if (game is null) return false;

        PaksPath = result.AfterDirectory;
        SetGame(game);
        _gameChosenFor = PaksPath.Trim();
        EngineSource = EngineSource.Manual;
        AesText = string.Join(Environment.NewLine, source.AesKeys ?? []);
        SelectedMode = Modes.First(mode => mode.Mode == ExportMode.Raw);
        IncludeRegex = ExcludeRegex = UsmapPath = "";
        ScheduleScan(TimeSpan.FromMilliseconds(300));
        SetSelection(paths, ExportSelectionOrigin.Compare);
        return true;
    }

    [RelayCommand]
    private void ClearSelection() => SetSelection(null);

    public void SetFilter(string? include, string? exclude)
    {
        if (include is not null) IncludeRegex = include;
        if (exclude is not null) ExcludeRegex = exclude;
    }

    public void SetPaksPath(string path) => PaksPath = path;

    // ---------------------------------------------------------------- browse commands

    [RelayCommand]
    private async Task BrowsePaksFolder()
    {
        var path = await DialogService.PickFolderAsync("Dialog.PickPaks", PaksPath);
        if (path is not null) SetPaksPath(path);
    }

    [RelayCommand]
    private async Task BrowsePaksFile()
    {
        var path = await DialogService.PickContainerAsync(PaksPath);
        if (path is not null) SetPaksPath(path);
    }

    [RelayCommand]
    private async Task BrowseOutput()
    {
        var path = await DialogService.PickFolderAsync("Dialog.PickOut", OutputPath);
        if (path is not null) OutputPath = path;
    }

    [RelayCommand]
    private async Task BrowseUsmap()
    {
        var picked = await DialogService.PickUsmapAsync(string.IsNullOrEmpty(UsmapPath) ? PaksPath : UsmapPath);
        if (picked is not null) UsmapPath = picked;
    }

    [RelayCommand]
    private async Task BrowseRetoc() =>
        RetocPath = await DialogService.PickExecutableAsync(NullIfEmpty(RetocPath) ?? _settings.RetocPath) ?? RetocPath;

    [RelayCommand]
    private async Task BrowseOodle() =>
        OodlePath = await DialogService.PickLibraryAsync(NullIfEmpty(OodlePath) ?? _settings.OodlePath) ?? OodlePath;

    [RelayCommand]
    private async Task BrowseZlib() =>
        ZlibPath = await DialogService.PickLibraryAsync(NullIfEmpty(ZlibPath) ?? _settings.ZlibPath) ?? ZlibPath;

    [RelayCommand]
    private async Task BrowseVgmStream() =>
        VgmStreamPath = await DialogService.PickExecutableAsync(NullIfEmpty(VgmStreamPath) ?? _settings.VgmStreamPath) ?? VgmStreamPath;

    [RelayCommand]
    private async Task BrowseFFmpeg() =>
        FFmpegPath = await DialogService.PickExecutableAsync(NullIfEmpty(FFmpegPath) ?? _settings.FFmpegPath) ?? FFmpegPath;

    [RelayCommand]
    private async Task BrowseCriHcaKey() => CriHcaKeyPath = await DialogService.PickCriHcaKeyAsync(CriHcaKeyPath) ?? CriHcaKeyPath;

    [RelayCommand]
    private async Task BrowseRadAudioDecoder() =>
        RadAudioDecoderPath = await DialogService.PickExecutableAsync(RadAudioDecoderPath) ?? RadAudioDecoderPath;

    [RelayCommand]
    private async Task CopyCommand()
    {
        if (CopyToClipboard is not null && !string.IsNullOrEmpty(CommandLine)) await CopyToClipboard(CommandLine);
    }

    [RelayCommand]
    private void OpenOutput() => ShellHelper.OpenFolder(LastOutputDirectory);

    [RelayCommand]
    private void OpenErrors() => ShellHelper.OpenFile(Path.Combine(LastOutputDirectory, "errors.csv"));

    [RelayCommand]
    private void OpenLog()
    {
        if (CanOpenLog) ShellHelper.OpenFile(LogPath);
    }

    [RelayCommand]
    private void OpenApplicationLog() => LogRequested?.Invoke();

    [RelayCommand]
    private void ApplyRecent(RecentGame? game)
    {
        if (game is null) return;

        OutputPath = game.OutputPath;
        AesText = string.Join(Environment.NewLine, _settings.ReadKeys(game));
        UsmapPath = game.UsmapPath;
        if (Enum.TryParse<ExportMode>(game.Mode, out var m))
            SelectedMode = Modes.FirstOrDefault(x => x.Mode == m) ?? SelectedMode;
        PaksPath = game.PaksPath;

        // A game-specific profile cannot be detected, only remembered; a plain engine version is
        // detected again, which also corrects an old wrong guess.
        if (Enum.TryParse<EGame>(game.Game, out var g) && Games.FirstOrDefault(x => x.Value == g) is { } remembered)
        {
            SetGame(remembered);
            if (!remembered.Label.StartsWith("Unreal Engine ", StringComparison.Ordinal))
            {
                _gameChosenFor = PaksPath.Trim();
                EngineSource = EngineSource.Manual;
            }
        }
    }

    [RelayCommand]
    private void RemoveRecent(RecentGame? game)
    {
        if (game is null) return;
        _settings.Recent.Remove(game);
        if (_persistPreferences) _settings.Save();
        Recent.Remove(game);
        OnPropertyChanged(nameof(HasRecent));
    }

    // ---------------------------------------------------------------- run commands

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task DryRun()
    {
        if (!CanStart) return;
        var options = ToOptions();
        BeginOutcome(options);
        State = RunState.Preparing;
        ProgressIndeterminate = true;
        try
        {
            // The inline selection is sufficient. A preview must not create an output folder
            // or a paths file just to satisfy CLI validation.
            options.PathsFile = null;
            var plan = await _service.DryRunAsync(options);
            if (_disposed) return;
            ShowPlan(plan);
            State = RunState.Idle;
            Notify("Notification.Plan.Title",
                L.Format("Notification.Plan.Body", plan.Packages, plan.LooseFiles));
        }
        catch (Exception e)
        {
            if (!_disposed) Fail(e);
        }
        finally
        {
            if (!_disposed) { ProgressIndeterminate = false; RunQueuedScan(); }
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task Start()
    {
        if (!CanStart) return;
        var options = ToOptions();
        await RunExport(options, remember: true);
    }

    [RelayCommand(CanExecute = nameof(CanContinuePrevious))]
    private async Task ContinuePrevious()
    {
        if (!CanContinuePrevious || _previousRun is null) return;
        var options = ExportService.Clone(_previousRun);
        options.Resume = true;
        await RunExport(options, remember: false);
    }

    [RelayCommand(CanExecute = nameof(CanPrepareFailedSelection))]
    private void PrepareFailedSelection()
    {
        if (!CanPrepareFailedSelection) return;
        SetSelection(_failedInputPaths.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private void RefreshFailedSelection()
    {
        OnPropertyChanged(nameof(CanPrepareFailedSelection));
        OnPropertyChanged(nameof(FailedSelectionText));
        PrepareFailedSelectionCommand.NotifyCanExecuteChanged();
    }

    private async Task RunExport(Options options, bool remember)
    {
        BeginOutcome(options);
        // Even a preparation failure belongs to this request, not an older cancelled job.
        _previousRun = ExportService.Clone(options);
        State = RunState.Preparing;
        _exportActive = true;
        _progressGeneration++;
        if (_trackPerformance) Performance.Start();
        ProgressIndeterminate = true;
        try
        {
            if (remember && _persistPreferences) RememberRun();
            var summary = await _service.ExportAsync(options);
            if (_disposed) return;
            LastOutputDirectory = summary.OutputDirectory;
            ShowSummary(summary, options.Mode);
            if (summary.FailedInputPaths.Count > 0) _runFailureCategory = DiagnosticCategory.File;
            if (!summary.Cancelled && options.PaksDirectory == PaksPath.Trim())
                _failedInputPaths = summary.FailedInputPaths;
            if (summary.ExitCode == 0) _previousRun = null;
            State = summary.Cancelled ? RunState.Cancelled
                : summary.ExitCode == 0 ? RunState.Done
                : RunState.DoneWithErrors;
            NotifyExportResult(summary);
        }
        catch (Exception e)
        {
            if (!_disposed) Fail(e);
        }
        finally
        {
            _exportActive = false;
            _progressGeneration++;
            if (_trackPerformance) Performance.Stop();
            if (!_disposed)
            {
                ProgressIndeterminate = false;
                OnPropertyChanged(nameof(HasErrorsFile));
                RefreshPreviousRun();
                RunQueuedScan();
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (_disposed || !CanCancel) return;
        State = RunState.Cancelling;
        _service.Cancel();
    }

    // ---------------------------------------------------------------- outcome presentation

    private void BeginOutcome(Options options)
    {
        LastOutputDirectory = "";
        OutcomeSource = options.PaksDirectory;
        OutcomeDestination = options.OutputDirectory;
        _failedInputPaths = [];
        RefreshFailedSelection();
        _runFailureCategory = DiagnosticCategory.General;
        ErrorHeadline = "";
        ErrorHint = "";
        SummaryTitle = "";
        OutcomeWarning = false;
        Summary.Clear();
        OnPropertyChanged(nameof(HasSummary));
        ProgressFraction = 0;
        ProgressProcessed = ProgressWritten = ProgressFailed = ProgressRate = ProgressEta = ProgressElapsed = ProgressRawBudget = "";
    }

    private void RefreshDiagnosticDetails()
    {
        OnPropertyChanged(nameof(OutcomeCategory));
        OnPropertyChanged(nameof(ShowRunError));
        OnPropertyChanged(nameof(SourceFailureText));
        OnPropertyChanged(nameof(ReviewFailureText));
    }

    private void ClearInlineDiagnostic(DiagnosticCategory category = DiagnosticCategory.General)
    {
        if (!HasError || FailureStep == WorkflowStep.Run) return;
        if (category != DiagnosticCategory.General && category != _runFailureCategory) return;
        _runFailureCategory = DiagnosticCategory.General;
        ErrorHeadline = "";
        ErrorHint = "";
    }

    private void Fail(Exception e)
    {
        switch (e)
        {
            case OperationCanceledException when State == RunState.Cancelling:
                State = RunState.Cancelled;
                Log.Warn(L["Status.Cancelled"], DiagnosticCategory.Cancelled);
                SummaryTitle = L["Status.Cancelled"];
                Notify("Notification.Export.Cancelled.Title", L["Notification.Export.Cancelled.Body"]);
                return;

            case UserFacingException u:
                _runFailureCategory = u.Category;
                ErrorHint = u.Hint ?? "";
                ErrorHeadline = u.Headline;
                Log.Problem(u);
                break;

            default:
                ErrorHeadline = L["Error.Unexpected"];
                ErrorHint = e.Message;
                Log.Error(e.ToString());
                break;
        }

        State = RunState.Failed;
        Notify("Notification.Export.Failed.Title", ErrorNotificationText(),
            AppNotificationSeverity.Error);
    }

    private string ErrorNotificationText() => string.IsNullOrWhiteSpace(ErrorHint)
        ? ErrorHeadline
        : $"{ErrorHeadline}: {ErrorHint}";

    private void NotifyExportResult(ExportSummary summary)
    {
        if (summary.Cancelled)
        {
            Notify("Notification.Export.Cancelled.Title", L["Notification.Export.Cancelled.Body"]);
            return;
        }

        var failed = summary.FailedEntries + summary.FailedObjects;
        if (summary.ExitCode == 0)
        {
            Notify("Notification.Export.Done.Title",
                L.Format("Notification.Export.Done.Body", summary.Exported, summary.Written));
        }
        else
        {
            Notify("Notification.Export.Errors.Title",
                L.Format("Notification.Export.Errors.Body", failed), AppNotificationSeverity.Warning);
        }
    }

    private void Notify(string titleKey, string message,
        AppNotificationSeverity severity = AppNotificationSeverity.Information) =>
        NotificationRequested?.Invoke(new AppNotification(L[titleKey], message, "export", severity));

    private void ApplyProgress(ExportProgress p)
    {
        if (State == RunState.Preparing) State = RunState.Running;
        ProgressIndeterminate = false;
        ProgressFraction = p.Fraction;
        ProgressProcessed = $"{p.Processed:N0} / {p.Total:N0}";
        ProgressWritten = p.Written.ToString("N0");
        ProgressFailed = p.Failed.ToString("N0");
        ProgressRate = L.Format("Progress.PerSecond", p.RatePerSecond);
        ProgressEta = p.Eta is { } eta ? Format.Duration(eta) : "—";
        ProgressElapsed = Format.Duration(p.Elapsed);
        ProgressRawBudget = p.RawInputBudget is { } b
            ? L.Format("Export.Budget.Progress", Format.Bytes(b.ReservedBytes), Format.Bytes(b.CapacityBytes), b.WaitingEntries) : "";
    }

    private void ShowSummary(ExportSummary s, ExportMode mode)
    {
        OutcomeWarning = !s.Cancelled && s.ExitCode != 0;
        SummaryTitle = s.Cancelled
            ? L.Format("Summary.Cancelled", Format.Duration(s.Elapsed))
            : L.Format(s.ExitCode == 0 ? "Summary.Done" : "Summary.DoneWithErrors", Format.Duration(s.Elapsed));

        Summary.Clear();
        Summary.Add(new SummaryLine(L["Summary.Processed"], s.Processed.ToString("N0")));
        Summary.Add(new SummaryLine(L["Summary.Exported"], s.Exported.ToString("N0")));
        Summary.Add(new SummaryLine(L["Summary.Written"], s.Written.ToString("N0")));
        if (s.IoStoreConverted > 0) Summary.Add(new SummaryLine(L["Summary.IoStore"], s.IoStoreConverted.ToString("N0")));
        Summary.Add(new SummaryLine(L["Summary.NothingToDo"], s.NothingToDo.ToString("N0")));
        if (mode == ExportMode.Full) Summary.Add(new SummaryLine(L["Summary.NoConverter"], s.NoConverter.ToString("N0")));
        if (s.FailedEntries > 0) Summary.Add(new SummaryLine(L["Summary.FailedEntries"], s.FailedEntries.ToString("N0")));
        if (s.FailedObjects > 0) Summary.Add(new SummaryLine(L["Summary.FailedObjects"], s.FailedObjects.ToString("N0")));
        if (s.RawInputBudget is { } b)
            Summary.Add(new SummaryLine(L["Export.Budget.Peak"], Format.Bytes(b.PeakReservedBytes)));
        Summary.Add(new SummaryLine(L["Summary.Output"], s.OutputDirectory));
        OnPropertyChanged(nameof(HasSummary));
    }

    private void ShowPlan(ExportPlan p)
    {
        SummaryTitle = L["Plan.Title"];
        Summary.Clear();
        Summary.Add(new SummaryLine(L["Plan.Selected"], p.Selected.ToString("N0")));
        Summary.Add(new SummaryLine(L["Plan.AlreadyDone"], p.AlreadyDone.ToString("N0")));
        Summary.Add(new SummaryLine(L["Plan.SkippedByMode"], p.SkippedByMode.ToString("N0")));
        Summary.Add(new SummaryLine(L["Plan.Packages"], p.Packages.ToString("N0")));
        Summary.Add(new SummaryLine(L["Plan.LooseFiles"], p.LooseFiles.ToString("N0")));
        if (p.Mode != ExportMode.Legacy) Summary.Add(new SummaryLine(L["Plan.Payloads"], p.Payloads.ToString("N0")));
        if (p.Mode == ExportMode.Legacy) Summary.Add(new SummaryLine(L["Plan.IoStore"], p.IoStorePackages.ToString("N0")));
        Summary.Add(new SummaryLine(L["Plan.Mappings"], p.MappingsPath ?? L["Common.None"]));
        if (p.RawInputBudgetBytes is { } bytes)
        {
            Summary.Add(new SummaryLine(L["Export.Budget.Label"], bytes == 0 ? L["Export.Budget.Disabled"] : Format.Bytes(bytes)));
            if (p.RawInputOversizedEntries > 0)
                Summary.Add(new SummaryLine(L["Export.Budget.Oversized"], p.RawInputOversizedEntries.ToString("N0")));
            if (p.RawInputUnknownSizeEntries > 0)
                Summary.Add(new SummaryLine(L["Export.Budget.Unknown"], p.RawInputUnknownSizeEntries.ToString("N0")));
        }
        Summary.Add(new SummaryLine(L["Summary.Output"], p.OutputDirectory));
        OnPropertyChanged(nameof(HasSummary));
    }

    private void RememberRun()
    {
        if (_settings.RememberPaths)
        {
            _settings.LastPaksPath = PaksPath;
            _settings.LastOutputPath = OutputPath;
            _settings.LastGame = SelectedGame.Value.ToString();
        }

        var options = ToOptions();
        _settings.Remember(new RecentGame
        {
            // The resolved container folder names the game even when the user picked its root.
            Name = GuessGameName(_detectedFor ?? PaksPath),
            PaksPath = PaksPath,
            OutputPath = OutputPath,
            Game = options.Game.ToString(),
            Mode = options.Mode.ToString(),
            PendingKeys = options.AesKeys,
            UsmapPath = UsmapPath ?? "",
            LastUsed = DateTime.Now
        });
        _settings.Save();

        Recent.Clear();
        foreach (var r in _settings.Recent) Recent.Add(r);
        OnPropertyChanged(nameof(HasRecent));
    }

    /// <summary>"D:\Games\MyGame\MyGame\Content\Paks" → "MyGame": the first folder above Content.</summary>
    private static string GuessGameName(string path)
    {
        var full = path.Trim().TrimEnd('\\', '/');
        if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;

        var parts = full.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var content = Array.FindLastIndex(parts, p => p.Equals("Content", StringComparison.OrdinalIgnoreCase));
        if (content > 0) return parts[content - 1];

        return parts.Length > 0 ? parts[^1] : full;
    }

    private static List<GameOption> BuildGames()
    {
        var all = Enum.GetValues<EGame>().Distinct().ToList();

        // Plain engine versions first, newest at the top; game-specific overrides after them.
        var engine = all
            .Where(g => g.ToString().StartsWith("GAME_UE", StringComparison.Ordinal))
            .Select(g => (Game: g, Version: ParseVersion(g.ToString())))
            .Where(t => t.Version is not null)
            .OrderByDescending(t => t.Version!.Value.Major).ThenByDescending(t => t.Version!.Value.Minor)
            .Select(t => new GameOption(t.Game, $"Unreal Engine {t.Version!.Value.Major}.{t.Version.Value.Minor}"))
            .ToList();

        var specific = all
            .Where(g => !g.ToString().StartsWith("GAME_UE", StringComparison.Ordinal) && g.ToString().StartsWith("GAME_", StringComparison.Ordinal))
            .OrderBy(g => g.ToString(), StringComparer.Ordinal)
            .Select(g => new GameOption(g, g.ToString()[5..]));

        return [.. engine, .. specific];
    }

    private static (int Major, int Minor)? ParseVersion(string name)
    {
        var body = name["GAME_UE".Length..].Split('_');
        return body.Length == 2 && int.TryParse(body[0], out var major) && int.TryParse(body[1], out var minor)
            ? (major, minor)
            : null;
    }
}
