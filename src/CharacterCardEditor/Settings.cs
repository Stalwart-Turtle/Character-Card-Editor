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
    public static List<string> RecentFiles { get; private set; } = new();
    /// <summary>The SillyTavern user whose characters folder is the working card cache
    /// (Selection mode). Remembered until the ST location is removed.</summary>
    public static string? StUser { get; private set; }
    /// <summary>Last directory browsed in Selection mode.</summary>
    public static string? LastSelectionDir { get; private set; }
    /// <summary>Sort method remembered for Selection mode (A-Z, Z-A, Newest, Oldest).</summary>
    public static string SelSort { get; private set; } = "A-Z";

    private static readonly string[] SortMethods = { "A-Z", "Z-A", "Newest", "Oldest" };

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
            RecentFiles = node?["recentFiles"]?.AsArray()
                .Select(n => n?.GetValue<string>() ?? "")
                .Where(s => s.Length > 0).Take(5).ToList() ?? new List<string>();
            StUser = node?["stUser"]?.GetValue<string>();
            LastSelectionDir = node?["lastSelectionDir"]?.GetValue<string>();
            string? sort = node?["selSort"]?.GetValue<string>();
            SelSort = sort is not null && SortMethods.Contains(sort) ? sort : "A-Z";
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

    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var json = JsonSerializer.Serialize(
            new { stLocation = StLocation, recentFiles = RecentFiles, stUser = StUser,
                  lastSelectionDir = LastSelectionDir, selSort = SelSort });
        File.WriteAllText(SettingsPath, json, new UTF8Encoding(false));
    }

    public static void SetStLocation(string folder)
    {
        StLocation = folder;
        Save();
    }

    public static void RemoveStLocation()
    {
        StLocation = null;
        StUser = null; // the remembered working cache goes with it
        Save(); // recent history and the browsed directory stay
    }

    public static void SetStUser(string? user)
    {
        StUser = user;
        Save();
    }

    public static void SetLastSelectionDir(string? dir)
    {
        LastSelectionDir = dir;
        Save();
    }

    public static void SetSelSort(string method)
    {
        if (!SortMethods.Contains(method)) return;
        SelSort = method;
        Save();
    }

    /// <summary>Remembers an opened card (most recent first, max 5).</summary>
    public static void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 5) RecentFiles.RemoveRange(5, RecentFiles.Count - 5);
        Save();
    }

    public static void ClearRecent()
    {
        RecentFiles.Clear();
        Save();
    }
}