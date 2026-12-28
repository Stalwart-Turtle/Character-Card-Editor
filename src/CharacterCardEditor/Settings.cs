using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CharacterCardEditor;

/// <summary>
/// Tiny persisted app settings (currently just the SillyTavern install
/// location), stored as JSON in %APPDATA%\CharacterCardEditor\settings.json
/// so the choice survives restarts.
/// </summary>
public static class AppSettings
{
    public static string? StLocation { get; private set; }

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CharacterCardEditor", "settings.json");

    public static void Load()
    {
        StLocation = null;
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var node = JsonNode.Parse(File.ReadAllText(SettingsPath));
            StLocation = node?["stLocation"]?.GetValue<string>();
            if (StLocation is not null && !Directory.Exists(StLocation)) StLocation = null;
        }
        catch
        {
            // A corrupt settings file must never prevent the app from starting.
        }
    }

    /// <summary>
    /// Validates a candidate SillyTavern install folder. The user-visible
    /// criteria are Start.bat + start.sh in the folder; we also require the
    /// public\ directory the server actually serves (that is where /img/...
    /// resolves from), which catches "wrong folder that happens to have those
    /// two files" cases.
    /// </summary>
    public static (bool Ok, string Reason) ValidateStLocation(string folder)
    {
        var missing = new List<string>();
        if (!Directory.Exists(folder)) return (false, "the folder does not exist");
        if (!File.Exists(Path.Combine(folder, "Start.bat"))) missing.Add("Start.bat");
        if (!File.Exists(Path.Combine(folder, "start.sh"))) missing.Add("start.sh");
        if (!Directory.Exists(Path.Combine(folder, "public"))) missing.Add("public\\ directory");
        return missing.Count == 0
            ? (true, "")
            : (false, $"not a SillyTavern install — missing: {string.Join(", ", missing)}");
    }

    public static void SetStLocation(string folder)
    {
        StLocation = folder;
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var json = JsonSerializer.Serialize(new { stLocation = StLocation });
        File.WriteAllText(SettingsPath, json, new UTF8Encoding(false));
    }

    public static void RemoveStLocation()
    {
        StLocation = null;
        try { if (File.Exists(SettingsPath)) File.Delete(SettingsPath); }
        catch { /* best effort */ }
    }
}