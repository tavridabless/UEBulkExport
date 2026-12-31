using System.Collections.Concurrent;
using UEBulkExport.Gui.Services;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Tests;

public sealed class ToolchainManagerTests
{
    [Fact]
    public async Task Configured_paths_win_and_diagnostics_only_read_the_files()
    {
        using var temp = new TempDir();
        var ffmpeg = temp.File(OperatingSystem.IsWindows() ? "fixture-ffmpeg.exe" : "fixture-ffmpeg");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var absentRetoc = Path.Combine(temp.Path, "missing-retoc");
        var report = await ToolchainManager.InspectAsync(
            new Options { FFmpegPath = ffmpeg, RetocPath = absentRetoc }, null, null, CancellationToken.None);

        var audio = Assert.Single(report, item => item.Name == "FFmpeg");
        Assert.Equal(ToolStatus.Found, audio.Status);
        Assert.Equal(ffmpeg, audio.Path);
        Assert.Null(audio.Version);
        var retoc = Assert.Single(report, item => item.Name == "retoc");
        Assert.Equal(ToolStatus.InvalidPath, retoc.Status);
        Assert.Equal(absentRetoc, retoc.Path);
        Assert.False(File.Exists(absentRetoc));
        Assert.Contains(report, item => item.Name == "Unreal Editor" &&
            item.Status == (OperatingSystem.IsWindows() ? ToolStatus.NotConfigured : ToolStatus.Unsupported));
    }

    [Fact]
    public async Task Audio_inventory_uses_the_same_search_order_as_export()
    {
        using var temp = new TempDir();
        var path = temp.File(OperatingSystem.IsWindows() ? ".data/ffmpeg.exe" : ".data/ffmpeg");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var options = new Options { OutputDirectory = temp.Path };
        var runtimePath = Audio.ResolveExecutable(null, "ffmpeg", Natives.CandidateDirectories(options).Where(Directory.Exists));
        var report = await ToolchainManager.InspectAsync(options, null, null, CancellationToken.None);

        var ffmpeg = Assert.Single(report, item => item.Name == "FFmpeg");
        Assert.Equal(runtimePath, ffmpeg.Path);
        Assert.NotNull(ffmpeg.Path);
    }

    [Fact]
    public async Task Cli_inventory_runs_without_a_game_and_reports_an_invalid_override()
    {
        using var temp = new TempDir();
        var absent = Path.Combine(temp.Path, "ffmpeg");
        var sink = new RecordingSink();
        Log.AddSink(sink);
        try
        {
            Assert.Equal(0, await CliRunner.RunAsync(["tools", "--ffmpeg", absent]));
            Assert.Contains(sink.Entries, entry => entry.Level == LogLevel.Raw &&
                entry.Message.Contains("FFmpeg: file unavailable", StringComparison.Ordinal) &&
                entry.Message.Contains(absent, StringComparison.Ordinal));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public async Task Settings_command_displays_the_shared_inventory()
    {
        using var temp = new TempDir();
        var absent = Path.Combine(temp.Path, "invalid-ffmpeg");
        var settings = new SettingsViewModel(new AppSettings { FFmpegPath = absent })
        {
            ConversionToolPaths = () => (absent, "", absent)
        };

        await settings.CheckToolsCommand.ExecuteAsync(null);

        var entry = Assert.Single(settings.ToolDiagnostics, item => item.Name == "FFmpeg");
        Assert.Equal(absent, entry.Path);
        Assert.NotEmpty(entry.Status);
        Assert.NotEmpty(entry.Platform);
        Assert.NotEmpty(entry.Version);
    }

    [Fact]
    public async Task Cancelled_inventory_does_not_start_discovery()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ToolchainManager.InspectAsync(
            new Options(), null, null, new CancellationToken(canceled: true)));
    }

    private sealed class RecordingSink : ILogSink
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public void Write(in LogEntry entry) => Entries.Enqueue(entry);
    }
}
