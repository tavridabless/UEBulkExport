using System.Text.Json;
using System.Text.Json.Serialization;

namespace UEBulkExport.Gui.Services;

/// <summary>
/// Per-user preferences and recent profiles. The JSON file holds mapping paths and credential
/// references. Secret values are stored separately by the operating system.
/// </summary>
public sealed class AppSettings
{
    public static string DataDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("UEBULKEXPORT_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                try { return Path.GetFullPath(overridden); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UEBulkExport");
        }
    }

    public static string FilePath => Path.Combine(DataDirectory, "settings.json");

    private string? _filePath;
    private IKeyVault? _keyVault;
    private string SettingsPath => _filePath ??= Path.GetFullPath(FilePath);
    private IKeyVault Vault => _keyVault ??= KeyVault.ForSettings(SettingsPath);

    [JsonInclude]
    public Guid Revision { get; private set; }

    [JsonInclude]
    public List<Guid> RetiredKeyReferences { get; private set; } = [];

    public string Language { get; set; } = "";
    public string Theme { get; set; } = "Light";
    public bool RememberPaths { get; set; } = true;
    public bool ConfirmCloseWhileRunning { get; set; } = true;
    public bool TransparencyEnabled { get; set; } = true;
    public bool NotificationsEnabled { get; set; } = true;
    public int DefaultThreads { get; set; } = Math.Max(1, Environment.ProcessorCount - 1);

    public string LastPaksPath { get; set; } = "";
    public string LastOutputPath { get; set; } = "";
    public string LastGame { get; set; } = "";

    public string RetocPath { get; set; } = "";
    public string OodlePath { get; set; } = "";
    public string ZlibPath { get; set; } = "";
    public string VgmStreamPath { get; set; } = "";
    public string FFmpegPath { get; set; } = "";

    public string ConversionSourcePath { get; set; } = "";
    public string ConversionSourceVersion { get; set; } = "4.27";
    public string ConversionUsmapPath { get; set; } = "";
    public string UModelPath { get; set; } = "";
    public string TargetProjectPath { get; set; } = "";
    public string UnrealEditorPath { get; set; } = "";
    public string ConversionDestinationPath { get; set; } = "/Game/ConvertedDump";

    public double WindowWidth { get; set; } = 1240;
    public double WindowHeight { get; set; } = 820;

    public List<RecentGame> Recent { get; set; } = [];
    public List<string> EnabledPlugins { get; set; } = [];

    // Every property is written, defaults included. Skipping CLR defaults would drop a switch the
    // user turned off (false is the default for bool), and the initializer would then turn it back
    // on at the next start.
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// The language chosen in the installer wizard, written next to the executable as
    /// installer.json. It only applies until the user picks a language in Settings.
    /// </summary>
    public static string? InstallerLanguage()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "installer.json");
            if (!File.Exists(path)) return null;

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("Language", out var language) &&
                   language.ValueKind == JsonValueKind.String &&
                   language.GetString() is { Length: > 0 } code
                ? code
                : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static AppSettings Load() => Load(FilePath);

    internal static AppSettings Load(string path, IKeyVault? vault = null)
    {
        path = Path.GetFullPath(path);
        AppSettings settings;
        try
        {
            settings = ReadFile(path);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn("Could not read settings. The existing file was kept.");
            settings = new AppSettings();
        }

        settings._filePath = path;
        settings._keyVault = vault;
        if (settings.Recent.Any(game => game.PendingKeys is not null)) settings.Save();
        return settings;
    }

    public void Save()
    {
        var created = new List<Guid>();
        var committed = false;
        try
        {
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var settingsLock = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var exists = File.Exists(path);
            var previous = ReadFile(path);
            if (previous.Revision != Revision)
            {
                Log.Warn("Settings changed in another instance. Restart UEBulkExport before saving again.");
                return;
            }

            RetiredKeyReferences = previous.RetiredKeyReferences;
            if (exists && Recent.All(profile => profile.PendingKeys is null) && Serialize(this) == Serialize(previous))
            {
                CleanRetiredKeys(path, previous);
                return;
            }

            var snapshot = (AppSettings)MemberwiseClone();
            snapshot.Revision = Guid.NewGuid();
            snapshot.Recent = new List<RecentGame>(Recent.Count);
            foreach (var profile in Recent)
            {
                if (profile.PendingKeys is not { } keys)
                {
                    snapshot.Recent.Add(profile);
                    continue;
                }

                var references = StoreKeys(keys, created);
                if (references is null && profile.NeedsKeyMigration)
                {
                    Log.Warn("Could not migrate profile keys into the system vault. The original settings were kept.");
                    return;
                }
                if (references is null)
                    Log.Warn("Could not save new profile keys in the system vault. Existing stored keys were kept.");

                snapshot.Recent.Add(profile.WithKeyReferences(references ?? profile.KeyReferences));
            }

            var retained = snapshot.Recent.SelectMany(profile => profile.KeyReferences).ToHashSet();
            snapshot.RetiredKeyReferences = previous.RetiredKeyReferences
                .Concat(previous.Recent.SelectMany(profile => profile.KeyReferences))
                .Concat(created).Distinct().Where(id => !retained.Contains(id)).ToList();

            WriteFile(path, snapshot);
            committed = true;
            Revision = snapshot.Revision;
            RetiredKeyReferences = snapshot.RetiredKeyReferences;
            for (var index = 0; index < Recent.Count; index++)
            {
                Recent[index].KeyReferences = snapshot.Recent[index].KeyReferences;
                Recent[index].PendingKeys = null;
                Recent[index].NeedsKeyMigration = false;
            }

            CleanRetiredKeys(path, snapshot);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn("Could not save settings. The existing file was kept.");
        }
        finally
        {
            if (!committed) DeleteKeys(created);
        }
    }

    internal IReadOnlyList<string> ReadKeys(RecentGame game)
    {
        if (game.PendingKeys is { } pending) return pending.Where(key => !string.IsNullOrWhiteSpace(key)).ToArray();

        var keys = new List<string>(game.KeyReferences.Count);
        foreach (var id in game.KeyReferences)
        {
            var key = Vault.Read(id);
            if (string.IsNullOrEmpty(key))
            {
                Log.Warn("Could not read all keys for the selected profile from the system vault. Enter the keys again.");
                return [];
            }
            keys.Add(key);
        }

        return keys;
    }

    private List<Guid>? StoreKeys(IEnumerable<string> keys, List<Guid> created)
    {
        var references = new List<Guid>();
        foreach (var key in keys.Where(key => !string.IsNullOrWhiteSpace(key)))
        {
            var reference = Guid.NewGuid();
            var result = Vault.Store(reference, key);
            if (result != VaultWriteResult.Failed) created.Add(reference);
            if (result != VaultWriteResult.Stored) return null;
            references.Add(reference);
        }
        return references;
    }

    private void CleanRetiredKeys(string path, AppSettings snapshot)
    {
        var remaining = snapshot.RetiredKeyReferences.Where(reference => !Vault.Delete(reference)).ToList();
        if (remaining.Count > 0) Log.Warn("Could not remove all retired profile keys. Cleanup will be retried.");
        if (remaining.Count == snapshot.RetiredKeyReferences.Count) return;

        snapshot.RetiredKeyReferences = remaining;
        try
        {
            WriteFile(path, snapshot);
            RetiredKeyReferences = remaining;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not update the vault cleanup list. Cleanup will be retried.");
        }
    }

    private void DeleteKeys(IEnumerable<Guid> references)
    {
        foreach (var reference in references)
        {
            if (!Vault.Delete(reference)) Log.Warn("Could not roll back a new credential in the system vault.");
        }
    }

    private static void WriteFile(string path, AppSettings settings) =>
        AtomicFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));

    private static AppSettings ReadFile(string path) =>
        File.Exists(path) ? Deserialize(File.ReadAllText(path)) : new AppSettings();

    internal static string Serialize(AppSettings settings) => JsonSerializer.Serialize(settings, JsonOptions);

    internal static AppSettings Deserialize(string json)
    {
        var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

        // An explicit null in the file (a hand edit, or an older version) replaces the initializer,
        // and the pages call Trim() on these paths directly.
        ReplaceNullStrings(loaded);
        loaded.Recent ??= [];
        loaded.EnabledPlugins ??= [];
        loaded.RetiredKeyReferences ??= [];
        loaded.RetiredKeyReferences.RemoveAll(id => id == Guid.Empty);
        loaded.Recent.RemoveAll(game => game is null);
        foreach (var game in loaded.Recent)
        {
            ReplaceNullStrings(game);
            game.KeyReferences ??= [];
            game.KeyReferences.RemoveAll(id => id == Guid.Empty);
        }

        return loaded;
    }

    private static void ReplaceNullStrings(object target)
    {
        foreach (var property in target.GetType().GetProperties())
        {
            if (property.PropertyType == typeof(string) && property.CanWrite && property.GetValue(target) is null)
                property.SetValue(target, "");
        }
    }

    /// <summary>Puts the game at the top of the recent list, replacing an older entry for the same folder.</summary>
    public void Remember(RecentGame game)
    {
        var previous = Recent.FirstOrDefault(r => string.Equals(r.PaksPath, game.PaksPath, StringComparison.OrdinalIgnoreCase));
        if (previous is not null)
        {
            game.KeyReferences = previous.KeyReferences;
            game.NeedsKeyMigration = previous.NeedsKeyMigration;
            if (game.PendingKeys is not { Count: > 0 }) game.PendingKeys = previous.PendingKeys;
        }

        Recent.RemoveAll(r => string.Equals(r.PaksPath, game.PaksPath, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, game);
        if (Recent.Count > 12) Recent.RemoveRange(12, Recent.Count - 12);
    }
}

public sealed class RecentGame
{
    public string Name { get; set; } = "";
    public string PaksPath { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public string Game { get; set; } = "";
    public string Mode { get; set; } = "";
    public List<Guid> KeyReferences { get; set; } = [];

    // Write new profiles without the legacy property, even when migration must be retried later.
    [JsonPropertyName("AesKeys")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyAesKeys
    {
        get => null;
        set
        {
            PendingKeys = value ?? [];
            NeedsKeyMigration = true;
        }
    }

    internal List<string>? PendingKeys { get; set; }
    internal bool NeedsKeyMigration { get; set; }

    internal RecentGame WithKeyReferences(List<Guid> references)
    {
        var profile = (RecentGame)MemberwiseClone();
        profile.KeyReferences = references;
        profile.PendingKeys = null;
        profile.NeedsKeyMigration = false;
        return profile;
    }
    public string UsmapPath { get; set; } = "";
    public DateTime LastUsed { get; set; } = DateTime.Now;
}
