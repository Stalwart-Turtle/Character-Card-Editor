using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CharacterCardEditor;

/// <summary>
/// Per-card "pending edits" store so an uncommitted working copy survives the
/// app closing (or crashing). While a card has uncommitted edits the working
/// copy — the committed root plus whatever uncommitted text sits in the edit
/// pane — is written here keyed by the card's file path, on close, on crash
/// handlers, and periodically while dirty. The entry is restored when the card
/// is opened again, and removed when the card is saved in place or reverted
/// with Revert Card. Stored in %APPDATA%\CharacterCardEditor\pending.json.
/// </summary>
public static class PendingEdits
{
    private static readonly Dictionary<string, JsonNode> Entries =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CharacterCardEditor", "pending.json");

    private static string Key(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');

    private static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(StorePath)) return;
            var node = JsonNode.Parse(File.ReadAllText(StorePath));
            if (node?["entries"] is not JsonObject entries) return;
            foreach (var (key, value) in entries)
                if (key.Length > 0 && value is JsonObject) Entries[key] = value;
        }
        catch
        {
            // A corrupt pending store must never prevent the app from starting.
        }
    }

    /// <summary>The stored entry for <paramref name="path"/> (root/pane/field), or null.</summary>
    public static JsonNode? Get(string path)
    {
        Load();
        return Entries.TryGetValue(Key(path), out var entry) ? entry : null;
    }

    public static void Set(string path, JsonNode root, string pane, string field)
    {
        Load();
        Entries[Key(path)] = new JsonObject
        {
            ["root"] = root,
            ["pane"] = pane,
            ["field"] = field,
        };
        Save();
    }

    public static bool Remove(string path)
    {
        Load();
        bool removed = Entries.Remove(Key(path));
        if (removed) Save();
        return removed;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            var entries = new JsonObject();
            foreach (var (key, value) in Entries) entries[key] = value;
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { entries }), new UTF8Encoding(false));
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch
        {
            // Persistence is best effort — never throw from here.
        }
    }
}