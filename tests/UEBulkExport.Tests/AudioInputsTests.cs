namespace UEBulkExport.Tests;

public sealed class AudioInputsTests
{
    [Fact]
    public void Discovers_loose_sound_banks_and_movies_beside_the_Paks_folder()
    {
        using var temp = new TempDir();
        var paks = temp.Dir("Build", "Probe", "Content", "Paks");
        var output = temp.Dir("Build", "Probe", "Recovered");
        temp.File("Build", "Probe", "Content", "Movies", "Scene.MP4");
        temp.File("Build", "Probe", "Banks", "Soundtrack.acb");
        temp.File("Build", "Probe", "Banks", "Soundtrack.awb");
        temp.File("Build", "Probe", "Recovered", "old.ogg");
        temp.File("Build", "Unrelated", "private.ogg");
        temp.File("Build", "Probe", "Engine.dll");

        var options = new Options { PaksDirectory = paks, OutputDirectory = output };
        var paths = AudioInputs.Discover(options, CancellationToken.None).Select(file => file.Path)
            .Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["Probe/Banks/Soundtrack.acb", "Probe/Banks/Soundtrack.awb", "Probe/Content/Movies/Scene.MP4"], paths);
    }

    [Fact]
    public void Replacing_a_loose_companion_invalidates_the_audio_resume_profile()
    {
        using var temp = new TempDir();
        var paks = temp.Dir("Game", "Content", "Paks");
        var awb = temp.File("Game", "Content", "Audio", "Bank.awb");
        var output = temp.Dir("Export");
        var options = new Options
        {
            PaksDirectory = paks, OutputDirectory = output, Mode = ExportMode.Full, AudioFormat = AudioFormat.Ogg
        };
        var profile = ResumeJournal.CreateProfile(options);

        File.WriteAllBytes(awb, [1, 2, 3]);

        Assert.NotEqual(profile, ResumeJournal.CreateProfile(options));
    }
}
