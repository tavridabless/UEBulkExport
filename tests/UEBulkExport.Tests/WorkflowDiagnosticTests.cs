using System.Collections.Concurrent;
using CUE4Parse.UE4.Exceptions;

namespace UEBulkExport.Tests;

public sealed class WorkflowDiagnosticTests
{
    [Theory]
    [InlineData("--paks", DiagnosticCategory.Source, "source")]
    [InlineData("--usmap", DiagnosticCategory.Mappings, "mappings")]
    [InlineData("--ffmpeg", DiagnosticCategory.Tool, "tool")]
    public async Task Cli_reports_the_category_and_failure_exit_code(string option, DiagnosticCategory category, string tag)
    {
        using var temp = new TempDir();
        var missing = Path.Combine(temp.Path, "missing");
        string[] paths = option == "--paks"
            ? ["--paks", missing]
            : ["--paks", temp.Path, option, missing];
        using var log = new RecordingSink();

        var exit = await CliRunner.RunAsync(["--mode", "list", .. paths]);

        Assert.Equal(1, exit);
        var entry = Assert.Single(log.Entries, item => item.Level == LogLevel.Problem &&
            item.Message.Contains(missing, StringComparison.Ordinal));
        Assert.Equal(category, entry.Category);
        Assert.StartsWith($"[{tag}] ", entry.DisplayMessage);
        Assert.DoesNotContain($"[{tag}]", entry.Message);
    }

    [Fact]
    public async Task Cli_returns_the_cancellation_exit_code_and_category()
    {
        using var log = new RecordingSink();
        Assert.Equal(2, await CliRunner.RunAsync(["--paks", "unused-source"], new CancellationToken(canceled: true)));
        Assert.Contains(log.Entries, item => item.Category == DiagnosticCategory.Cancelled &&
            item.Level == LogLevel.Warn && item.Message == "cancelled");
    }

    [Fact]
    public void Ambiguous_and_corrupt_mappings_have_the_same_category()
    {
        using var temp = new TempDir();
        var invalid = temp.File("first.usmap");
        temp.File("second.usmap");
        Assert.Equal(DiagnosticCategory.Mappings,
            Assert.Throws<UserFacingException>(() => Discovery.FindMappings(temp.Path, null)).Category);
        Assert.Equal(DiagnosticCategory.Mappings,
            Assert.Throws<UserFacingException>(() => BulkExporter.OpenMappings(invalid)).Category);

        Assert.True(BulkExporter.IsMappingsFailure(new ParserException("Package has unversioned properties but mapping file is missing, can't serialize")));
        Assert.True(BulkExporter.IsMappingsFailure(new ParserException("Missing prop mappings for type Example")));
        Assert.False(BulkExporter.IsMappingsFailure(new ParserException("Unexpected error reading an unrelated mapping index")));
    }

    [Fact]
    public void A_native_loader_failure_is_reported_as_a_tool_problem()
    {
        using var temp = new TempDir();
        var invalidLibrary = temp.File("not-a-native-library.dll");
        var error = Assert.Throws<UserFacingException>(() => Natives.Initialize(new Options { ZlibPath = invalidLibrary }));
        Assert.Equal(DiagnosticCategory.Tool, error.Category);
    }

    [Fact]
    public async Task Cancellation_keeps_completed_files_and_the_existing_csv_for_real_file_failures()
    {
        using var temp = new TempDir();
        using var cancellation = new CancellationTokenSource();
        var output = Path.Combine(temp.Path, "out");
        using var exporter = new BulkExporter(new Options
        {
            PaksDirectory = temp.Dir("paks"), OutputDirectory = output, Mode = ExportMode.Raw,
            Threads = 1, Verbose = true
        });
        var successful = new SyntheticGameFile("Game/finished.bin", 1, () => [7]);
        var failure = new SyntheticGameFile("Game/diagnostic,fixture.bin", read: () =>
            throw new IOException("  first, \"quoted\" line\r\nprivate continuation"));
        var cancelled = new SyntheticGameFile("Game/not-written.bin", read: () =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            return [8];
        });
        using var log = new RecordingSink();

        var summary = await exporter.RunAsync([successful, failure, cancelled], cancellation.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(2, summary.ExitCode);
        Assert.Equal([failure.Path], summary.FailedInputPaths);
        Assert.Equal([7], File.ReadAllBytes(Path.Combine(output, "Game", "finished.bin")));
        Assert.False(File.Exists(Path.Combine(output, "Game", "not-written.bin")));
        Assert.Contains(successful.Path, File.ReadAllText(Path.Combine(output, "_completed.raw.txt")));
        Assert.Equal(["path,exception,message", "\"Game/diagnostic,fixture.bin\",\"IOException\",\"first, \"\"quoted\"\" line\""],
            File.ReadAllLines(Path.Combine(output, "errors.csv")));
        Assert.Contains(log.Entries, item => item.Category == DiagnosticCategory.File &&
            item.Message.Contains(failure.Path, StringComparison.Ordinal));
        Assert.Contains(log.Entries, item => item.Category == DiagnosticCategory.Cancelled &&
            item.Message.Contains("finished entries", StringComparison.Ordinal));
    }

    private sealed class RecordingSink : ILogSink, IDisposable
    {
        internal ConcurrentQueue<LogEntry> Entries { get; } = new();

        internal RecordingSink() => Log.AddSink(this);

        public void Write(in LogEntry entry) => Entries.Enqueue(entry);

        public void Dispose() => Log.RemoveSink(this);
    }
}
