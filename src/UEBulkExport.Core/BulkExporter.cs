using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.Engine.Animation;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Options;

namespace UEBulkExport;

public sealed partial class BulkExporter : IDisposable
{
    private const long SmallRawEntryBytes = 1024 * 1024;

    private readonly Options _options;
    private readonly ExportOptions _exportOptions;
    private readonly ExportOptions _animExportOptions;
    private readonly ExportOptions _worldExportOptions;
    private readonly DefaultFileProvider _provider;
    private readonly bool _ownsProvider;
    private readonly Lazy<Audio> _audio;
    private readonly ConcurrentBag<ExportError> _errors = [];
    private ResumeJournal? _journal;
    private string? _stagingRun;
    private FileStream? _outputLock;
    private RawInputByteBudget? _rawInputBudget;

    private int _processed, _exported, _skipped, _failed, _failedObjects, _written, _unsupported, _retocPackages;

    private readonly record struct ExportError(string Path, string Exception, string Message, string? InputPath);
    private readonly record struct WorkResult(bool Wrote, bool HadErrors, IReadOnlyList<string>? Outputs = null);
    private static readonly string[] LegacyPayloadExtensions = [".uexp", ".ubulk", ".uptnl", ".m.ubulk"];

    /// <summary>Raised every few seconds while a run is in progress, and once more when it ends.</summary>
    public event Action<ExportProgress>? ProgressChanged;

    /// <summary>Every container the provider saw, filled in by <see cref="Mount"/>.</summary>
    public IReadOnlyList<ContainerInfo> Containers { get; private set; } = [];

    /// <summary>The entries the provider can read, keyed by container path. Valid after <see cref="Mount"/>.</summary>
    public IEnumerable<GameFile> AllFiles => _provider.Files.Values;

    public BulkExporter(Options options) : this(options, null) { }

    private BulkExporter(Options options, DefaultFileProvider? mountedProvider)
    {
        _options = options;
        _audio = new Lazy<Audio>(() => new Audio(options));
        _exportOptions = options.ToExportOptions();
        _animExportOptions = options.ToAnimExportOptions();
        _worldExportOptions = options.ToWorldExportOptions();

        _ownsProvider = mountedProvider is null;
        _provider = mountedProvider ?? new DefaultFileProvider(
            options.PaksDirectory,
            SearchOption.AllDirectories,
            new VersionContainer(options.Game, options.Platform));
    }

    // ------------------------------------------------------------------ mounting

    public void Mount() => Mount(allowEmpty: false);

    private void Mount(bool allowEmpty)
    {
        try
        {
            _provider.Initialize();
            ContainerAesKeys.Submit(_provider, _options.AesKeys);
            _provider.Mount();
        }
        catch (UserFacingException error)
        {
            error.ClassifyIfUnspecified(DiagnosticCategory.Source);
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new UserFacingException(DiagnosticCategory.Source, "Could not read the source containers.", error.Message);
        }

        Log.Info($"mounted {_provider.MountedVfs.Count} container(s), {_provider.Files.Count} entries");
        foreach (var vfs in _provider.MountedVfs)
            Log.Info($"  {vfs.Name}: {vfs.FileCount} entries");

        Containers = CollectContainers();

        if (!allowEmpty && _provider.Files.Count == 0)
            throw new UserFacingException(DiagnosticCategory.Source,
                $"No readable entries in {_options.PaksDirectory}.",
                "If the containers are encrypted, supply the key with --aes 0x<64 hex chars>.");

        ReportLockedContainers();

        if (_options.UsmapPath is not null)
        {
            _provider.MappingsContainer = OpenMappings(_options.UsmapPath);
            Log.Info($"mappings: {_options.UsmapPath}");
        }

        TryQuietly(() => _provider.LoadLocalization());
        TryQuietly(() => _provider.LoadVirtualPaths());
    }

    internal static FileUsmapTypeMappingsProvider OpenMappings(string path)
    {
        try { return new FileUsmapTypeMappingsProvider(path); }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new UserFacingException(DiagnosticCategory.Mappings, $"Could not read mappings: {path}", error.Message);
        }
    }

    private List<ContainerInfo> CollectContainers()
    {
        var list = _provider.MountedVfs
            .Select(vfs => new ContainerInfo(vfs.Name, vfs.FileCount, false, null))
            .ToList();

        // global.utoc carries shared script and name data rather than assets; the provider folds
        // it into GlobalData instead of mounting it, so it is expected to look "unloaded".
        list.AddRange(_provider.UnloadedVfs
            .Where(vfs => !vfs.Name.StartsWith("global.", StringComparison.OrdinalIgnoreCase))
            .Select(vfs => new ContainerInfo(vfs.Name, 0, true, vfs.EncryptionKeyGuid.ToString())));

        return list;
    }

    private void ReportLockedContainers()
    {
        var locked = Containers.Where(c => c.IsLocked).ToList();
        if (locked.Count == 0) return;

        Log.Warn($"{locked.Count} container(s) stayed locked - wrong or missing AES key:", DiagnosticCategory.Source);
        foreach (var vfs in locked)
            Log.Warn($"  {vfs.Name} (key guid {vfs.EncryptionKeyGuid})");
    }

    /// <summary>
    /// Shipping UE5 packages store properties unversioned, so without a mappings file nothing at
    /// all can be deserialized. Find that out on one package up front rather than after ten
    /// thousand identical failures.
    /// </summary>
    public void VerifyMappings(IReadOnlyList<GameFile> files)
    {
        if (!_options.RequiresMappings) return;

        var probe = files.FirstOrDefault(f => f.IsUePackage);
        if (probe is null) return;

        try
        {
            _provider.LoadPackage(probe);
        }
        catch (ParserException error) when (IsMappingsFailure(error))
        {
            if (_options.UsmapPath is not null)
                throw new UserFacingException(DiagnosticCategory.Mappings,
                    "The selected mappings do not describe the package properties.",
                    "Use a .usmap from the same game build or try --mode raw for a byte-exact export.");

            throw new UserFacingException(DiagnosticCategory.Mappings,
                "This build stores properties unversioned and cannot be read without a mappings file.",
                """
                  Every shipping Unreal Engine 5 build is like this, and no tool can work around it:
                  the packages hold hashes where the property names should be.

                  Two ways forward:

                    1. Supply a .usmap and run again:
                         UEBulkExport ... --usmap "path\to\Mappings.usmap"
                       Drop a single .usmap next to this executable and it is picked up on its own.
                       See the README for how to generate one from the running game with UE4SS.

                    2. Take a byte-exact dump instead, which needs no mappings:
                         UEBulkExport ... --mode raw
                """);
        }
    }

    // CUE4Parse uses ParserException for several unrelated failures, so match its specific mappings diagnostics.
    internal static bool IsMappingsFailure(ParserException error) =>
        error is MappingException ||
        error.Message.Contains("mapping file is missing", StringComparison.OrdinalIgnoreCase) ||
        error.Message.Contains("Missing prop mappings", StringComparison.OrdinalIgnoreCase) ||
        error.Message.Contains("No property mappings found", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ selection

    public IReadOnlyList<GameFile> SelectFiles(CancellationToken cancellationToken = default) =>
        SelectFiles(cancellationToken, allowEmpty: false);

    private IReadOnlyList<GameFile> SelectFiles(CancellationToken cancellationToken, bool allowEmpty,
        Func<GameFile, bool>? predicate = null)
    {
        var include = Cli.CompileFilter(_options.IncludeRegex, "--include");
        var exclude = Cli.CompileFilter(_options.ExcludeRegex, "--exclude");

        cancellationToken.ThrowIfCancellationRequested();
        IEnumerable<GameFile> candidates = _provider.Files.Values;
        if (_options.Mode == ExportMode.Full && _options.WriteAssets && WantsPortableAudio)
            candidates = candidates.Concat(AudioInputs.Discover(_options, cancellationToken))
                .DistinctBy(AudioInputIdentity, StringComparer.OrdinalIgnoreCase);
        var selected = candidates
            .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Where(file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (predicate is null || predicate(file)) &&
                       (_options.SelectedPaths is null || _options.SelectedPaths.Contains(file.Path)) &&
                       (include is null || Matches(include, file.Path, "--include")) &&
                       (exclude is null || !Matches(exclude, file.Path, "--exclude"));
            })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        cancellationToken.ThrowIfCancellationRequested();

        if (!allowEmpty && selected.Count == 0 && (include is not null || exclude is not null || _options.SelectedPaths is not null))
            throw new UserFacingException(
                "The filters matched nothing.",
                "Check --include / --exclude, or run with --mode list to see the container paths.");

        if (selected.Count == 0 && _options.Mode == ExportMode.Legacy)
            throw new UserFacingException("No files were found to extract.",
                "Run --mode list to inspect the container.");

        return selected;
    }

    private static bool Matches(Regex filter, string path, string argument)
    {
        try { return filter.IsMatch(path); }
        catch (RegexMatchTimeoutException)
        {
            throw new UserFacingException($"The {argument} filter took too long to match a container path.",
                "Simplify the regular expression, or use --paths-file to select entries by exact path.");
        }
    }

    public static ContainerListing GetListing(IReadOnlyCollection<GameFile> files)
    {
        var extensions = new Dictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
        var folders = new Dictionary<string, int>(StringComparer.Ordinal);
        var folderLookup = folders.GetAlternateLookup<ReadOnlySpan<char>>();
        long totalBytes = 0;
        foreach (var file in files)
        {
            var extension = file.Extension.ToLowerInvariant();
            var group = extensions.GetValueOrDefault(extension);
            extensions[extension] = (checked(group.Count + 1), checked(group.Bytes + file.Size));

            var path = file.Path.AsSpan();
            var separator = path.IndexOf('/');
            var folder = separator < 0 ? path : path[..separator];
            folderLookup.TryGetValue(folder, out var count);
            folderLookup[folder] = checked(count + 1);
            totalBytes = checked(totalBytes + file.Size);
        }

        var byExtension = extensions
            .Select(g => new ContainerListing.ExtensionGroup("." + g.Key, g.Value.Count, g.Value.Bytes))
            .OrderByDescending(g => g.Bytes)
            .ToList();

        var topFolders = folders
            .Select(g => new ContainerListing.FolderGroup(g.Key, g.Value))
            .OrderByDescending(g => g.Count)
            .ToList();

        return new ContainerListing(byExtension, topFolders, files.Count, totalBytes);
    }

    public void PrintListing(IReadOnlyList<GameFile> files)
    {
        var listing = GetListing(files);

        Log.Raw("");
        Log.Raw($"{"extension",-24}{"count",10}{"size, MB",14}");
        Log.Raw(new string('-', 48));

        foreach (var group in listing.ByExtension)
            Log.Raw($"{group.Extension,-24}{group.Count,10}{group.Bytes / 1048576.0,14:N1}");

        Log.Raw(new string('-', 48));
        Log.Raw($"{"TOTAL",-24}{listing.TotalCount,10}{listing.TotalBytes / 1048576.0,14:N1}");

        Log.Raw("");
        Log.Raw("top level folders:");
        foreach (var group in listing.TopFolders)
            Log.Raw($"  {group.Folder,-32}{group.Count,8} entries");
    }

    /// <summary>Works out how each entry would be treated, without touching the disk.</summary>
    public ExportPlan BuildPlan(IReadOnlyList<GameFile> files)
    {
        var completed = ReadIndex();
        var work = files.Where(file => ShouldProcess(file, _options, completed)).ToList();

        var alreadyDone = files.Count(f => completed.Contains(f.Path));

        return new ExportPlan(
            _options.Mode,
            Path.GetFullPath(_options.OutputDirectory),
            _options.UsmapPath,
            files.Count,
            alreadyDone,
            files.Count - work.Count - alreadyDone,
            work.Count(f => f.IsUePackage),
            work.Count(f => !f.IsUePackage && !f.IsUePackagePayload),
            work.Count(f => f.IsUePackagePayload),
            work.Count(f => f.IsUePackage && f is FIoStoreEntry))
        {
            RawInputBudgetBytes = _options.Mode == ExportMode.Raw ? _options.MaxInFlightBytes : null,
            RawInputOversizedEntries = _options.Mode == ExportMode.Raw && _options.MaxInFlightBytes > 0
                ? work.Count(f => f.Size > _options.MaxInFlightBytes)
                : 0,
            RawInputUnknownSizeEntries = _options.Mode == ExportMode.Raw && _options.MaxInFlightBytes > 0
                ? work.Count(f => f.Size < 0)
                : 0
        };
    }

    public void PrintPlan(IReadOnlyList<GameFile> files) => PrintPlan(BuildPlan(files));

    public void PrintPlan(ExportPlan plan)
    {
        Log.Raw("");
        Log.Raw("dry run - nothing will be written");
        Log.Raw("");
        Log.Raw($"  mode                 {plan.Mode.ToString().ToLowerInvariant()}");
        Log.Raw($"  output               {plan.OutputDirectory}");
        Log.Raw($"  mappings             {plan.MappingsPath ?? "(none)"}");
        if (plan.RawInputBudgetBytes is { } budget)
        {
            Log.Raw(budget == 0 ? "  raw input budget     disabled" :
                $"  raw input budget     {budget / 1048576.0:N1} MiB (source bytes, not total RAM)");
            if (plan.RawInputOversizedEntries > 0)
                Log.Raw($"  oversized entries    {plan.RawInputOversizedEntries} (each runs alone)");
            if (plan.RawInputUnknownSizeEntries > 0)
                Log.Raw($"  unknown-size entries {plan.RawInputUnknownSizeEntries} (each runs alone)");
        }
        Log.Raw("");
        Log.Raw($"  entries selected     {plan.Selected}");
        Log.Raw($"  already done         {plan.AlreadyDone}");
        Log.Raw($"  skipped by mode      {plan.SkippedByMode}");
        if (plan.Mode == ExportMode.Legacy)
        {
            Log.Raw($"  packages to extract  {plan.Packages}");
            Log.Raw($"  loose files to copy  {plan.LooseFiles}");
            Log.Raw("  payloads             included with their packages");
            Log.Raw($"  IoStore conversion   {plan.IoStorePackages} package(s) via retoc");
            Log.Raw("  editor compatibility cooked assets only; supported types may load read-only");
        }
        else
        {
            Log.Raw($"  packages to {(plan.Mode == ExportMode.Raw ? "copy" : "parse"),-8} {plan.Packages}");
            Log.Raw($"  loose files to copy  {plan.LooseFiles}");
            Log.Raw($"  payload entries      {plan.Payloads}");
        }

        if (plan.Mode is ExportMode.Full)
        {
            Log.Raw("");
            Log.Raw($"  meshes as            {_options.MeshFormat}");
            Log.Raw($"  animations as        {_options.AnimFormat}");
            Log.Raw($"  textures as          {_options.TextureFormat}");
            if (_options.WriteAssets && _options.ConvertAudio)
                Log.Raw($"  audio as             {_options.AudioFormat}");
            Log.Raw($"  levels               {(_options.ExportWorlds ? "USD" : "skipped")}");
        }
    }

    // ------------------------------------------------------------------ driving

    public Task<ExportSummary> RunAsync(IReadOnlyList<GameFile> files, CancellationToken ct = default) =>
        RunAsync(files, ct, null);

    private async Task<ExportSummary> RunAsync(IReadOnlyList<GameFile> files, CancellationToken ct,
        Action<ExportSummary, string>? finalize)
    {
        if (_options.MaxInFlightBytes < 0)
            throw new UserFacingException("The raw source-byte budget cannot be negative.",
                "Use 0 to disable it.");
        _rawInputBudget = _options.Mode == ExportMode.Raw && _options.MaxInFlightBytes > 0
            ? new RawInputByteBudget(_options.MaxInFlightBytes)
            : null;

        List<GameFile> work;
        int preSkipped;
        Stopwatch clock;
        ExportSummary summary;

        try
        {
            Directory.CreateDirectory(_options.OutputDirectory);
            OpenStagingRun();
            if (WantsPortableAudio)
                _selectedCriFiles = files.Where(file => file.Extension.Equals("awb", StringComparison.OrdinalIgnoreCase) ||
                        file.Extension.Equals(".awb", StringComparison.OrdinalIgnoreCase))
                    .Select(AudioInputIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var profile = ResumeJournal.CreateProfile(_options);
            var completed = ReadIndex(profile);
            _journal = new ResumeJournal(IndexPath, _options.OutputDirectory, profile, overwrite: !_options.Resume);

            work = files.Where(file => ShouldProcess(file, _options, completed)).ToList();
            preSkipped = files.Count - work.Count;
            if (_options.Mode == ExportMode.Full && _options.ExportMaterials && _options.Threads > 1)
                Log.Warn("parallel material export may contend on shared dependencies; rerun with --threads 1 to resume only incomplete packages");

            Log.Info($"{work.Count} entries to process ({preSkipped} skipped by mode/resume), {_options.Threads} threads");
            if (_rawInputBudget is not null)
                Log.Info($"raw source-byte budget: {_options.MaxInFlightBytes / 1048576.0:N1} MiB; oversized entries run alone (not a total RAM limit)");

            clock = Stopwatch.StartNew();
            var cancelled = await ProcessWorkAsync(work, clock, ct);
            clock.Stop();
            WriteErrorReport();
            summary = new ExportSummary(
                clock.Elapsed, _processed, _exported, _written, _retocPackages,
                _skipped + preSkipped, _unsupported, _failed, _failedObjects,
                Path.GetFullPath(_options.OutputDirectory), cancelled)
            {
                RawInputBudget = _rawInputBudget?.Snapshot(),
                FailedInputPaths = _errors.Select(error => error.InputPath).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray()
            };
            finalize?.Invoke(summary, profile);
        }
        finally
        {
            CloseRun();
        }

        ProgressChanged?.Invoke(Snapshot(work.Count, clock, "done"));
        PrintSummary(summary);

        return summary;
    }

    private async Task<bool> ProcessWorkAsync(List<GameFile> work, Stopwatch clock, CancellationToken ct)
    {
        try
        {
            await using var progress = StartProgressReporter(work.Count, clock);

            var individualWork = _options.Mode == ExportMode.Legacy
                ? work.Where(f => !(f.IsUePackage && f is FIoStoreEntry)).ToList()
                : work;
            var batchCheckpoints = (_options.Mode == ExportMode.Raw || _options.AudioOnly) && _options.Threads > 1;

            await Parallel.ForEachAsync(individualWork,
                new ParallelOptions { MaxDegreeOfParallelism = _options.Threads, CancellationToken = ct },
                async (file, token) =>
                {
                    try
                    {
                        var result = await ProcessFileAsync(file, token);
                        if (result.Wrote) Interlocked.Increment(ref _exported);
                        else Interlocked.Increment(ref _skipped);

                        if (!result.HadErrors && _journal is { } journal)
                        {
                            // Journal flushes matter most when copying many small files. Keep
                            // other entries on the synchronous path without an extra queue hop.
                            if (batchCheckpoints && file.Size is >= 0 and <= SmallRawEntryBytes)
                                await journal.MarkDoneAsync(file.Path, result.Outputs ?? []);
                            else
                                journal.MarkDone(file.Path, result.Outputs ?? []);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        Interlocked.Increment(ref _failed);
                        RecordError(file.Path, e, file.Path);
                    }
                    finally
                    {
                        Interlocked.Increment(ref _processed);
                    }
                });

            // retoc is a single external conversion phase. Run independent entries first so a
            // cancelled retoc never discards progress that could already have been checkpointed.
            if (_options.Mode == ExportMode.Legacy)
                await ConvertIoStoreAsync(work, ct);

            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop cleanly: whatever finished is in the index, so the next run resumes from here.
            Log.Warn("cancelled - finished entries are recorded, run the same command again to resume", DiagnosticCategory.Cancelled);
            return true;
        }
    }

    private async Task ConvertIoStoreAsync(IReadOnlyList<GameFile> work, CancellationToken ct)
    {
        var packages = work.Where(f => f.IsUePackage && f is FIoStoreEntry).ToList();
        if (packages.Count == 0) return;

        var staging = CreateStagingDirectory("retoc");
        var checkpointed = 0;

        try
        {
            var executable = await Retoc.ResolveAsync(_options.RetocPath, ct);
            Log.Info($"converting {packages.Count} IoStore package(s) with retoc");
            await Retoc.ConvertAsync(executable, _options, _options.PaksDirectory, staging, ct);

            var stagedByRelativePath = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(staging, path), StringComparer.OrdinalIgnoreCase);
            var sharedOutputs = stagedByRelativePath.Where(entry => !IsLegacyPackageOutput(entry.Key))
                .Select(entry => entry.Value).ToList();
            var sharedPublished = false;

            // retoc converts full containers, even when only one checkpoint needs repair. Leave
            // already checkpointed package outputs in place and publish only the remaining work.
            foreach (var file in packages)
            {
                ct.ThrowIfCancellationRequested();
                var mainRelative = file.Path.Replace('/', Path.DirectorySeparatorChar);
                if (!stagedByRelativePath.TryGetValue(mainRelative, out var main))
                {
                    // One package retoc could not convert must not throw away all the others.
                    _failed++;
                    _processed++;
                    checkpointed++;
                    RecordError(file.Path, new IOException("retoc did not create this package"), file.Path);
                    continue;
                }

                var artifacts = new List<string>();
                foreach (var extension in LegacyPayloadExtensions)
                    if (stagedByRelativePath.TryGetValue(Path.ChangeExtension(mainRelative, extension), out var payload))
                        artifacts.Add(PublishStagedFile(staging, payload));
                artifacts.Add(PublishStagedFile(staging, main));
                if (!sharedPublished)
                {
                    artifacts.AddRange(sharedOutputs.Select(path => PublishStagedFile(staging, path)));
                    sharedPublished = true;
                }

                MarkDone(file.Path, artifacts);
                _retocPackages++;
                _exported++;
                _processed++;
                checkpointed++;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UserFacingException)
        {
            // retoc missing or unable to read this engine version: the explanation belongs on
            // screen, not in errors.csv. Ordinary entries are already checkpointed.
            var remaining = packages.Count - checkpointed;
            _failed += remaining;
            _processed += remaining;
            throw;
        }
        catch (Exception e)
        {
            var remaining = packages.Count - checkpointed;
            _failed += remaining;
            _processed += remaining;
            RecordError($"IoStore conversion ({remaining} incomplete packages)", e);
            Log.Warn("IoStore conversion failed; ordinary files were kept and the IoStore phase can be retried");
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    private void PrintSummary(ExportSummary s)
    {
        Log.Raw("");
        Log.Info(s.Cancelled ? $"cancelled after {s.Elapsed:hh\\:mm\\:ss}" : $"done in {s.Elapsed:hh\\:mm\\:ss}");
        Log.Info($"  entries processed : {s.Processed}");
        Log.Info($"  entries exported  : {s.Exported}");
        Log.Info($"  files written     : {s.Written}" +
                 (s.IoStoreConverted > 0 ? " (plus files written by retoc)" : ""));
        if (s.RawInputBudget is { } budget)
        {
            Log.Info($"  peak known input  : {budget.PeakReservedBytes / 1048576.0:N1} MiB reserved, {budget.PeakActiveEntries} concurrent entries (metadata sizes, not total RAM)");
            if (budget.UnknownSizeEntries > 0)
                Log.Info($"  unknown-size reads: {budget.UnknownSizeEntries} (each ran alone; excluded from byte counters)");
        }
        if (s.IoStoreConverted > 0)
            Log.Info($"  IoStore converted : {s.IoStoreConverted}");
        Log.Info($"  nothing to do     : {s.NothingToDo}");
        if (_options.Mode is ExportMode.Full)
            Log.Info($"  no converter      : {s.NoConverter}  (properties still written as .json)");

        var failureCategory = s.FailedInputPaths.Count > 0 ? DiagnosticCategory.File : DiagnosticCategory.General;
        if (s.FailedEntries > 0)
            Log.Warn($"  failed entries    : {s.FailedEntries}  (see errors.csv)", failureCategory);
        if (s.FailedObjects > 0)
            Log.Warn($"  failed objects    : {s.FailedObjects}  (see errors.csv)", failureCategory);

        Log.Info($"  output            : {s.OutputDirectory}");
    }

    /// <summary>Pure so it can be tested without a container: which entries a mode touches at all.</summary>
    internal static bool ShouldProcess(GameFile file, Options options, ISet<string> alreadyDone)
    {
        if (options.Resume && alreadyDone.Contains(file.Path)) return false;
        if (options.Mode == ExportMode.Full && (AudioInputs.IsHcaKeyPath(file.Path) ||
            options.CriHcaKeyPath is { } key && file is OsGameFile local &&
            string.Equals(Path.GetFullPath(key), local.ActualFile.FullName, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (options.AudioOnly) return file.IsUePackage || IsLooseAudio(file);
        if (options.Mode == ExportMode.Raw) return true;
        if (options.Mode == ExportMode.Legacy) return !file.IsUePackagePayload;
        if (file.IsUePackagePayload) return options.WriteRawPackages;
        if (file.IsUePackage) return true;

        return options.Mode == ExportMode.Full && (options.WriteRawMisc ||
            options.WriteAssets && options.ConvertAudio && options.AudioFormat != AudioFormat.Wav && IsLooseAudio(file));
    }

    // ------------------------------------------------------------------ per entry

    private async Task<WorkResult> ProcessFileAsync(GameFile file, CancellationToken ct)
    {
        if (_options.AudioOnly)
            return file.IsUePackage
                ? await ExportAudioPackageAsync(file, ct)
                : await ExportLooseSoundAsync(file, ct);

        if (_options.Mode == ExportMode.Raw)
        {
            using var reservation = _rawInputBudget is { } budget
                ? file.Size < 0
                    ? await budget.AcquireUnknownSizeAsync(ct).ConfigureAwait(false)
                    : await budget.AcquireAsync(file.Size, ct).ConfigureAwait(false)
                : null;
            ct.ThrowIfCancellationRequested();
            var path = OutputPath(file.Path);
            return new WorkResult(WriteBytes(path, file.Read()), false, [path]);
        }

        if (_options.Mode == ExportMode.Legacy)
        {
            if (!file.IsUePackage)
            {
                var path = OutputPath(file.Path);
                return new WorkResult(WriteBytes(path, file.Read()), false, [path]);
            }

            var wrotePackage = false;
            var packageOutputs = new List<string>();
            foreach (var (path, bytes) in _provider.SavePackage(file))
            {
                var output = OutputPath(path);
                wrotePackage |= WriteBytes(output, bytes);
                packageOutputs.Add(output);
            }
            return new WorkResult(wrotePackage, false, packageOutputs);
        }

        if (!file.IsUePackage)
        {
            if (_options.Mode == ExportMode.Full && _options.WriteAssets && WantsPortableAudio && IsLooseAudio(file))
                return await ExportLooseSoundAsync(file, ct);
            var path = OutputPath(file.Path);
            return new WorkResult(WriteBytes(path, file.Read()), false, [path]);
        }

        var wrote = false;
        var hadErrors = false;
        var outputs = new List<string>();

        if (_options.WriteRawPackages)
            foreach (var (path, bytes) in _provider.SavePackage(file))
            {
                var output = OutputPath(path);
                wrote |= WriteBytes(output, bytes);
                outputs.Add(output);
            }

        var package = _provider.LoadPackage(file);
        var exports = package.GetExports().ToArray();

        // The property dump and the asset conversion have to be separate passes: a session keys
        // its queue by object path, so queuing both for one object silently drops one of them.
        if (_options.WriteJson)
        {
            var result = await RunSessionAsync(session =>
            {
                foreach (var export in exports)
                {
                    // With --materials the material exporter writes its own <name>.json and would
                    // overwrite this one, so leave materials to it.
                    if (_options.ExportMaterials && export is UMaterialInterface) continue;
                    session.Add(new JsonPropertiesExporter(export));
                }
            }, file.Path, _exportOptions, ct);
            wrote |= result.Wrote;
            hadErrors |= result.HadErrors;
            outputs.AddRange(result.Outputs ?? []);
        }

        if (_options.WriteAssets && _options.Mode == ExportMode.Full)
        {
            // Animations, bare skeletons and levels each need a format glTF cannot provide,
            // so every group runs as its own pass with its own options.
            var standard = await RunSessionAsync(s => Queue(s, exports, ExportKind.Standard), file.Path, _exportOptions, ct);
            wrote |= standard.Wrote;
            hadErrors |= standard.HadErrors;
            outputs.AddRange(standard.Outputs ?? []);

            var animation = await RunSessionAsync(s => Queue(s, exports, ExportKind.Animation), file.Path, _animExportOptions, ct);
            wrote |= animation.Wrote;
            hadErrors |= animation.HadErrors;
            outputs.AddRange(animation.Outputs ?? []);

            if (_options.ExportWorlds)
            {
                var world = await RunSessionAsync(s => Queue(s, exports, ExportKind.World), file.Path, _worldExportOptions, ct);
                wrote |= world.Wrote;
                hadErrors |= world.HadErrors;
                outputs.AddRange(world.Outputs ?? []);
            }

            var sounds = await ExportSoundsAsync(exports, file, ct);
            wrote |= sounds.Wrote;
            hadErrors |= sounds.HadErrors;
            outputs.AddRange(sounds.Outputs ?? []);
        }

        return new WorkResult(wrote, hadErrors, outputs);
    }

    private enum ExportKind { Standard, Animation, World }

    private void Queue(ExportSession session, UObject[] exports, ExportKind kind)
    {
        foreach (var export in exports)
        {
            if (KindOf(export) != kind) continue;
            if (!_options.ExportMaterials && export is UMaterialInterface) continue;
            if (IsSoundExport(export)) continue;
            if (HasNothingToConvert(export)) continue;

            // Plenty of export types have no file form at all: components, user data, notifies.
            // The session says so by throwing; their properties are covered by the .json pass.
            try { session.Add(export); }
            catch (NotSupportedException) { Interlocked.Increment(ref _unsupported); }
        }
    }

    private static ExportKind KindOf(UObject export) => export switch
    {
        UWorld => ExportKind.World,
        UAnimationAsset or USkeleton => ExportKind.Animation,
        _ => ExportKind.Standard
    };

    /// <summary>
    /// Some assets exist only at runtime or describe a graph rather than data: render targets and
    /// media textures are filled by the engine and hold no pixels on disk, and a blend space is a
    /// set of rules for mixing other animations. Their properties still land in the .json pass.
    /// </summary>
    private static bool HasNothingToConvert(UObject export) =>
        export is UTextureRenderTarget or UMediaTexture or UBinkMediaTexture or UBlendSpaceBase;

    /// <summary>
    /// Runs one export session rooted at the output folder. CUE4Parse rebuilds the container path
    /// from each object's package, so the result mirrors the container tree without further work.
    /// </summary>
    private async Task<WorkResult> RunSessionAsync(Action<ExportSession> fill, string containerPath,
        ExportOptions options, CancellationToken ct)
    {
        var session = new ExportSession { MaxDegreeOfParallelism = 1 };
        fill(session);

        if (!session.HasQueuedItems) return default;

        var staging = CreateStagingDirectory("cue4parse");
        try
        {
            var results = await session.RunAsync(staging, options, ct: ct);
            var wrote = false;
            var hadErrors = false;
            var outputs = new List<string>();

            foreach (var result in results)
            {
                if (!result.Success)
                {
                    // "No converter for this type" is a statement about the library, not a problem
                    // with the asset, so keep it out of the error report.
                    if (result.Error is NotSupportedException)
                    {
                        Interlocked.Increment(ref _unsupported);
                        if (_options.Verbose) Log.Raw($"  - {result.ObjectPath}: {result.Error.Message}");
                        continue;
                    }

                    Interlocked.Increment(ref _failedObjects);
                    hadErrors = true;
                    RecordError($"{containerPath} :: {result.ObjectPath}",
                        result.Error ?? new Exception("exporter reported failure"), containerPath);
                    continue;
                }

                foreach (var path in result.DiskFilePaths ?? [])
                {
                    var output = PublishStagedFile(staging, path);
                    outputs.Add(output);
                    Interlocked.Increment(ref _written);
                    wrote = true;
                    if (_options.Verbose) Log.Raw($"  + {output}");
                }
            }

            return new WorkResult(wrote, hadErrors, outputs);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    // ------------------------------------------------------------------ output plumbing

    private string OutputPath(string containerPath)
    {
        if (!Path.IsPathRooted(containerPath))
        {
            var root = Path.GetFullPath(_options.OutputDirectory);
            var output = Path.GetFullPath(containerPath, root);
            var relative = Path.GetRelativePath(root, output);
            if (IsChildPath(relative) && !IsControlPath(relative))
            {
                if (_options.ScriptsOnly) ValidateScriptOutputPath(containerPath, relative, output, root);
                return output;
            }
        }

        throw new IOException($"The entry path cannot be written in the export folder: {containerPath}");
    }

    private static bool IsChildPath(string relative) => relative is not ("." or "..") &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
        !Path.IsPathRooted(relative);

    private static bool IsControlPath(string relative)
    {
        var separator = relative.IndexOf(Path.DirectorySeparatorChar);
        var top = separator < 0 ? relative.AsSpan() : relative.AsSpan(0, separator);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

        return top.Equals(".uebulk-staging", comparison) || top.Equals(".uebulk-export.lock", comparison) ||
               top.Equals("errors.csv", comparison) || top.Equals("UEBulkExport.log", comparison) ||
               top.Equals("_selection.txt", comparison) ||
               (top.StartsWith("_completed.", comparison) && top.EndsWith(".txt", comparison));
    }

    /// <summary>Object names come from the asset and can carry characters the filesystem rejects.</summary>
    internal static string SafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private bool WriteBytes(string path, byte[] data)
    {
        AtomicFile.WriteAllBytes(path, data);
        Interlocked.Increment(ref _written);

        if (_options.Verbose) Log.Raw($"  + {path}");
        return true;
    }

    // ------------------------------------------------------------------ resume index

    // A previous JSON or conversion run must not mark packages as extracted.
    private string IndexPath => Path.Combine(_options.OutputDirectory,
        $"_completed.{(_options.AudioOnly ? "audio" : _options.Mode.ToString().ToLowerInvariant())}.txt");

    private HashSet<string> ReadIndex(string? profile = null)
    {
        if (!_options.Resume || !File.Exists(IndexPath))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var completed = ResumeJournal.Load(IndexPath, _options.OutputDirectory,
            profile ?? ResumeJournal.CreateProfile(_options));
        if (_options.ScriptsOnly) completed.RemoveWhere(path => !CanUseScriptOutput(path));
        if (completed.Count > 0)
            Log.Info($"resuming: {completed.Count} entries already finished (pass --overwrite to redo them)");

        return completed;
    }

    private void MarkDone(string containerPath, IEnumerable<string> outputPaths)
    {
        _journal?.MarkDone(containerPath, outputPaths);
    }

    private void CloseRun()
    {
        try { _journal?.Dispose(); }
        finally
        {
            _journal = null;
            CloseStagingRun();
        }
    }

    // ------------------------------------------------------------------ crash-safe staging

    private string StagingBase => Path.Combine(_options.OutputDirectory, ".uebulk-staging");

    private void OpenStagingRun()
    {
        var lockPath = Path.Combine(_options.OutputDirectory, ".uebulk-export.lock");
        try
        {
            _outputLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new UserFacingException(
                "Another export is already using this output folder.",
                "Wait for it to finish, or choose a different output folder.");
        }

        // A drive root or a folder with restricted subfolders must not stop the export.
        foreach (var temporary in Directory.EnumerateFiles(_options.OutputDirectory, "*" + AtomicFile.TemporarySuffix,
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint }))
            AtomicFile.TryDelete(temporary);

        Directory.CreateDirectory(StagingBase);

        // Directories left by a killed process contain only unpublished files. A live run uses a
        // unique child, so normal cancellation removes only its own work below.
        foreach (var directory in Directory.EnumerateDirectories(StagingBase))
            TryDeleteDirectory(directory);

        _stagingRun = Path.Combine(StagingBase, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stagingRun);
    }

    private string CreateStagingDirectory(string kind)
    {
        if (_stagingRun is null) throw new InvalidOperationException("export staging is not open");
        var path = Path.Combine(_stagingRun, $"{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private string PublishStagedFile(string stagingRoot, string stagedPath)
    {
        var staged = Path.IsPathFullyQualified(stagedPath)
            ? Path.GetFullPath(stagedPath)
            : Path.GetFullPath(stagedPath, stagingRoot);
        var relative = Path.GetRelativePath(Path.GetFullPath(stagingRoot), staged);
        if (!IsChildPath(relative))
            throw new IOException($"Converter wrote outside its staging directory: {stagedPath}");

        var output = OutputPath(relative);
        AtomicFile.Publish(staged, output);
        return output;
    }

    private void CloseStagingRun()
    {
        if (_outputLock is null) return;

        if (_stagingRun is not null) TryDeleteDirectory(_stagingRun);
        _stagingRun = null;

        try
        {
            if (Directory.Exists(StagingBase) && !Directory.EnumerateFileSystemEntries(StagingBase).Any())
                Directory.Delete(StagingBase);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        _outputLock.Dispose();
        _outputLock = null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsLegacyPackageOutput(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".uasset", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".umap", StringComparison.OrdinalIgnoreCase) ||
               LegacyPayloadExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ diagnostics

    private void RecordError(string path, Exception e, string? inputPath = null)
    {
        if (!ShouldRecordSampleError()) return;
        var message = e.Message.Split('\n')[0].Trim();
        _errors.Add(new ExportError(path, e.GetType().Name, message, inputPath));

        if (_options.Verbose) Log.Error($"{path}: {e.GetType().Name}: {message}",
            inputPath is null ? DiagnosticCategory.General : DiagnosticCategory.File);
    }

    private void WriteErrorReport()
    {
        var path = Path.Combine(_options.OutputDirectory, "errors.csv");
        if (_errors.IsEmpty)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var temporary = AtomicFile.CreateTemporaryPath(path);
        try
        {
            using (var writer = new StreamWriter(temporary))
            {
                writer.WriteLine("path,exception,message");
                foreach (var error in _errors.OrderBy(e => e.Path, StringComparer.Ordinal))
                    writer.WriteLine($"{CsvField(error.Path)},{CsvField(error.Exception)},{CsvField(error.Message)}");
            }

            AtomicFile.Publish(temporary, path);
        }
        finally
        {
            AtomicFile.TryDelete(temporary);
        }

        Log.Raw("");
        Log.Warn("most common failures:");

        foreach (var group in _errors.GroupBy(e => $"{e.Exception}: {e.Message}")
                     .OrderByDescending(g => g.Count())
                     .Take(5))
            Log.Warn($"  [{group.Count(),6}] {group.Key}");
    }

    private static string CsvField(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private ExportProgress Snapshot(int total, Stopwatch clock, string phase)
    {
        var done = Volatile.Read(ref _processed);
        var rate = done / Math.Max(1.0, clock.Elapsed.TotalSeconds);
        TimeSpan? eta = done == 0 || total == 0
            ? null
            : TimeSpan.FromSeconds(Math.Min((total - done) / Math.Max(0.001, rate), TimeSpan.MaxValue.TotalSeconds / 2));

        return new ExportProgress(done, total, Volatile.Read(ref _written),
            Volatile.Read(ref _failed) + Volatile.Read(ref _failedObjects), clock.Elapsed, eta, phase)
        {
            RawInputBudget = _rawInputBudget?.Snapshot()
        };
    }

    private Timer StartProgressReporter(int total, Stopwatch clock)
    {
        return new Timer(_ =>
        {
            if (total == 0) return;
            ProgressChanged?.Invoke(Snapshot(total, clock, "running"));
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private static void TryQuietly(Action action)
    {
        try { action(); } catch { /* optional extras: localization tables, virtual paths */ }
    }

    public void Dispose()
    {
        try { CloseRun(); }
        finally { if (_ownsProvider) _provider.Dispose(); }
    }
}
