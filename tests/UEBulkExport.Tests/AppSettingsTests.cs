using UEBulkExport.Gui.Services;
using UEBulkExport.Gui.ViewModels;

namespace UEBulkExport.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void Switches_turned_off_survive_a_save_and_reload()
    {
        var settings = new AppSettings
        {
            RememberPaths = false,
            ConfirmCloseWhileRunning = false,
            TransparencyEnabled = false
        };

        var reloaded = AppSettings.Deserialize(AppSettings.Serialize(settings));

        Assert.False(reloaded.RememberPaths);
        Assert.False(reloaded.ConfirmCloseWhileRunning);
        Assert.False(reloaded.TransparencyEnabled);
    }

    [Fact]
    public void Settings_serialization_never_emits_legacy_key_values()
    {
        const string fixtureKey = "synthetic-legacy-key";
        const string json = """
            { "Recent": [ { "AesKeys": ["synthetic-legacy-key"], "UsmapPath": "fixture.usmap" } ] }
            """;

        var migratedJson = AppSettings.Serialize(AppSettings.Deserialize(json));

        Assert.DoesNotContain(fixtureKey, migratedJson);
        Assert.Contains("fixture.usmap", migratedJson);
    }

    [Fact]
    public async Task Legacy_profile_migrates_once_and_restores_keys_and_mapping_through_export()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();

        var first = AppSettings.Load(path, vault);
        var saved = File.ReadAllText(path);
        var profile = Assert.Single(first.Recent);

        Assert.Equal(2, profile.KeyReferences.Count);
        Assert.Null(profile.PendingKeys);
        Assert.DoesNotContain("AesKeys", saved);
        Assert.DoesNotContain("synthetic-key", saved);
        Assert.Equal("local/mappings.usmap", profile.UsmapPath);
        Assert.Equal(2, vault.StoreAttempts);

        var reloaded = AppSettings.Load(path, vault);
        using var export = new ExportViewModel(reloaded);
        export.ApplyRecentCommand.Execute(Assert.Single(reloaded.Recent));
        var options = export.ToOptions();

        Assert.Equal("sample-game", options.PaksDirectory);
        Assert.Equal("local/mappings.usmap", options.UsmapPath);
        Assert.Equal(["synthetic-key-one", "synthetic-key-two"], options.AesKeys);
        Assert.Equal(2, vault.StoreAttempts);
        Assert.DoesNotContain("synthetic-key", export.CommandLine);
        string? clipboard = null;
        export.CopyToClipboard = text =>
        {
            clipboard = text;
            return Task.CompletedTask;
        };
        await export.CopyCommandCommand.ExecuteAsync(null);
        Assert.NotEmpty(clipboard!);
        Assert.DoesNotContain("synthetic-key", clipboard!);
    }

    [Fact]
    public void Partial_vault_failure_keeps_the_legacy_file_and_migration_is_retryable()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var original = File.ReadAllBytes(path);
        var vault = new MemoryVault { FailAtStoreAttempt = 2 };

        var settings = AppSettings.Load(path, vault);

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(vault.Keys);
        Assert.Empty(Assert.Single(settings.Recent).KeyReferences);
        Assert.Equal(["synthetic-key-one", "synthetic-key-two"], settings.ReadKeys(settings.Recent[0]));

        vault.FailAtStoreAttempt = 0;
        settings.Save();

        Assert.Equal(2, vault.Keys.Count);
        Assert.DoesNotContain("AesKeys", File.ReadAllText(path));
        Assert.Equal("local/mappings.usmap", Assert.Single(settings.Recent).UsmapPath);
    }

    [Fact]
    public void Unavailable_vault_does_not_block_metadata_for_new_or_previously_migrated_profiles()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();
        var settings = AppSettings.Load(path, vault);
        var existing = Assert.Single(settings.Recent).KeyReferences.ToArray();
        vault.FailAllStores = true;

        settings.Remember(new RecentGame
        {
            PaksPath = "sample-game",
            UsmapPath = "updated.usmap",
            PendingKeys = ["synthetic-replacement"]
        });
        settings.Remember(new RecentGame
        {
            PaksPath = "new-game",
            UsmapPath = "new.usmap",
            PendingKeys = ["synthetic-new-key"]
        });
        settings.Theme = "Dark";
        settings.Save();
        var onDisk = File.ReadAllText(path);
        var reloaded = AppSettings.Load(path, vault);

        Assert.Equal("Dark", reloaded.Theme);
        var oldProfile = Assert.Single(reloaded.Recent, profile => profile.PaksPath == "sample-game");
        Assert.Equal("updated.usmap", oldProfile.UsmapPath);
        Assert.Equal(existing, oldProfile.KeyReferences);
        var newProfile = Assert.Single(reloaded.Recent, profile => profile.PaksPath == "new-game");
        Assert.Equal("new.usmap", newProfile.UsmapPath);
        Assert.Empty(newProfile.KeyReferences);
        Assert.DoesNotContain("synthetic-", onDisk);
    }

    [Fact]
    public void An_indeterminate_store_is_rolled_back_even_if_the_vault_wrote_the_key()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var original = File.ReadAllBytes(path);
        var vault = new MemoryVault { UncertainAtStoreAttempt = 2 };

        var settings = AppSettings.Load(path, vault);

        Assert.Equal(2, vault.StoreAttempts);
        Assert.Empty(vault.Keys);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Assert.Single(settings.Recent).KeyReferences);
    }

    [Fact]
    public void Locked_settings_file_rolls_back_new_credentials()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var original = File.ReadAllBytes(path);
        var vault = new MemoryVault();

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var settings = AppSettings.Load(path, vault);

            Assert.Equal(2, vault.StoreAttempts);
            Assert.Empty(vault.Keys);
            Assert.Empty(Assert.Single(settings.Recent).KeyReferences);
            Assert.Equal(original, File.ReadAllBytes(path));
        }

        Assert.DoesNotContain(Directory.EnumerateFiles(temp.Path), name => name.EndsWith(".uebulk-part", StringComparison.Ordinal));
    }

    [Fact]
    public void Replacing_and_removing_a_profile_retire_its_old_keys_without_reverting_newer_settings()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();
        var current = AppSettings.Load(path, vault);
        var stale = AppSettings.Load(path, vault);
        var oldReferences = Assert.Single(current.Recent).KeyReferences.ToArray();

        current.Remember(new RecentGame
        {
            PaksPath = "sample-game",
            UsmapPath = "new.usmap",
            PendingKeys = ["synthetic-replacement"]
        });
        current.Save();
        stale.Save();

        Assert.All(oldReferences, id => Assert.DoesNotContain(id, vault.Keys.Keys));
        var newReference = Assert.Single(Assert.Single(current.Recent).KeyReferences);
        Assert.Equal("synthetic-replacement", vault.Keys[newReference]);
        Assert.Equal("new.usmap", Assert.Single(AppSettings.Load(path, vault).Recent).UsmapPath);

        current.Recent.Clear();
        current.Save();

        Assert.Empty(vault.Keys);
        Assert.Empty(AppSettings.Load(path, vault).Recent);
    }

    [Fact]
    public void Credential_cleanup_can_retry_after_the_settings_process_restarts()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();
        var settings = AppSettings.Load(path, vault);
        var references = Assert.Single(settings.Recent).KeyReferences.ToArray();
        vault.FailAllDeletes = true;
        settings.Recent.Clear();

        settings.Save();
        var reloaded = AppSettings.Load(path, vault);

        Assert.Empty(reloaded.Recent);
        Assert.Equal(references, reloaded.RetiredKeyReferences);
        Assert.Equal(2, vault.Keys.Count);

        vault.FailAllDeletes = false;
        reloaded.Save();

        Assert.Empty(vault.Keys);
        Assert.Empty(AppSettings.Load(path, vault).RetiredKeyReferences);
    }

    [Fact]
    public void Closing_an_unchanged_instance_does_not_invalidate_the_other_instances_revision()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();
        var first = AppSettings.Load(path, vault);
        var second = AppSettings.Load(path, vault);

        second.Save();
        Assert.Equal(first.Revision, second.Revision);
        first.Theme = "Dark";
        first.Save();

        Assert.Equal("Dark", AppSettings.Load(path, vault).Theme);
    }

    [Fact]
    public void An_unavailable_saved_key_clears_the_previous_active_keys_but_keeps_profile_metadata()
    {
        using var temp = new TempDir();
        var path = WriteLegacyProfile(temp);
        var vault = new MemoryVault();
        var settings = AppSettings.Load(path, vault);
        var profile = Assert.Single(settings.Recent);
        vault.Keys.Remove(profile.KeyReferences[1]);
        using var export = new ExportViewModel(settings) { AesText = "synthetic-different-game-key" };

        export.ApplyRecentCommand.Execute(profile);
        var options = export.ToOptions();

        Assert.Empty(options.AesKeys);
        Assert.Equal("sample-game", options.PaksDirectory);
        Assert.Equal("local/mappings.usmap", options.UsmapPath);
    }

    [Fact]
    public void Null_strings_in_the_file_become_empty_instead_of_crashing_the_pages()
    {
        const string json = """
            { "ConversionUsmapPath": null, "UModelPath": null, "LastPaksPath": null, "Recent": null }
            """;

        var loaded = AppSettings.Deserialize(json);

        Assert.Equal("", loaded.ConversionUsmapPath);
        Assert.Equal("", loaded.UModelPath);
        Assert.Equal("", loaded.LastPaksPath);
        Assert.NotNull(loaded.Recent);
    }

    [Fact]
    public void Null_strings_inside_recent_games_become_empty()
    {
        const string json = """
            { "Recent": [ { "Name": null, "PaksPath": "D:\\Games\\MyGame", "UsmapPath": null, "AesKeys": null } ] }
            """;

        var game = Assert.Single(AppSettings.Deserialize(json).Recent);

        Assert.Equal("", game.Name);
        Assert.Equal("", game.UsmapPath);
        Assert.Empty(game.PendingKeys!);
    }

    private static string WriteLegacyProfile(TempDir temp)
    {
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, """
            {
              "RememberPaths": false,
              "Recent": [
                {
                  "PaksPath": "sample-game",
                  "UsmapPath": "local/mappings.usmap",
                  "AesKeys": ["synthetic-key-one", "synthetic-key-two"]
                }
              ]
            }
            """);
        return path;
    }

    private sealed class MemoryVault : IKeyVault
    {
        public Dictionary<Guid, string> Keys { get; } = [];
        public int StoreAttempts { get; private set; }
        public int FailAtStoreAttempt { get; set; }
        public bool FailAllStores { get; set; }
        public bool FailAllDeletes { get; set; }
        public int UncertainAtStoreAttempt { get; set; }

        public VaultWriteResult Store(Guid reference, string key)
        {
            StoreAttempts++;
            if (FailAllStores || StoreAttempts == FailAtStoreAttempt) return VaultWriteResult.Failed;
            Keys.Add(reference, key);
            return StoreAttempts == UncertainAtStoreAttempt ? VaultWriteResult.Uncertain : VaultWriteResult.Stored;
        }

        public string? Read(Guid reference) => Keys.GetValueOrDefault(reference);

        public bool Delete(Guid reference)
        {
            if (FailAllDeletes) return false;
            Keys.Remove(reference);
            return true;
        }
    }
}
