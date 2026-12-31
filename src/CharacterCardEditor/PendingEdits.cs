using System.IO;
using System.Security.Cryptography;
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
/// with Revert Card.
///
/// Stored as one JSON file per card under %APPDATA%\CharacterCardEditor\pending\,
/// named by a hash of the card's absolute path. Per-card files (rather than one
/// JSON blob for everything) mean a flush writes only that card's entry: memory
/// stays flat no matter how many cards carry uncommitted edits, and there is no
/// whole-store rewrite to get slow or fail as the count grows. (The previous
/// single-file design also had a fatal flaw: re-attaching a JsonNode that
/// already had a parent threw, silently dropping every flush after the first.)
/// </summary>
public static class PendingEdits
{
    private static string StoreDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CharacterCardEditor", "pending");

    private static string LegacyStorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CharacterCardEditor", "pending.json");

    private static string Key(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');

    private static string EntryFile(string path) =>
        Path.Combine(StoreDir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key(path))))[..32] + ".json");

    /// <summary>The stored entry for <paramref name="path"/> (root/pane/field), or null.</summary>
    public static JsonNode? Get(string path)
    {
        try
        {
            var file = EntryFile(path);
            if (!File.Exists(file)) return null;
            return JsonNode.Parse(File.ReadAllText(file));
        }
        catch
        {
            // A corrupt pending entry must never prevent the app from opening the card.
            return null;
        }
    }

    public static void Set(string path, JsonNode root, string pane, string field)
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            var file = EntryFile(path);
            var tmp = file + ".tmp";
            // 'path' is recorded so the store can be listed across directories
            // (the 'Pending Changes Cards' filter) without re-deriving hashes.
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { path, root, pane, field }), new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
        }
        catch
        {
            // Persistence is best effort — never throw from here.
        }
    }

    public static bool Remove(string path)
    {
        try
        {
            var file = EntryFile(path);
            if (!File.Exists(file)) return false;
            File.Delete(file);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when this card currently holds a pending (uncommitted) edit.
    /// Used to highlight edited cards in the Selection-mode gallery.</summary>
    public static bool Has(string path)
    {
        try
        {
            return File.Exists(EntryFile(path));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Every card with a stored pending edit, across all directories:
    /// (path, name) pairs. Entries written before the store recorded their path
    /// are attributed via the recent-files list when possible; entries whose
    /// origin cannot be determined are skipped until the card is flushed again.
    /// Best effort — a corrupt entry never throws.</summary>
    public static List<(string Path, string Name, JsonNode? Root)> ListAll()
    {
        var result = new List<(string, string, JsonNode?)>();
        try
        {
            if (!Directory.Exists(StoreDir)) return result;
            var byHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rp in AppSettings.RecentFiles)
                byHash[Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key(rp))))[..32]] = rp;
            foreach (var f in Directory.GetFiles(StoreDir, "*.json"))
            {
                string hash = Path.GetFileNameWithoutExtension(f).ToUpperInvariant();
                string? path = null;
                string name = "";
                JsonNode? root = null;
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(f));
                    path = node?["path"] is JsonNode pn ? pn.GetValue<string>() : null;
                    root = node?["root"];
                    name = (root?["data"]?["name"] ?? root?["name"])?.GetValue<string>() ?? "";
                }
                catch
                {
                    continue; // corrupt entry — skip silently
                }
                if (string.IsNullOrEmpty(path) && byHash.TryGetValue(hash, out var rp)) path = rp;
                // Pathless legacy entries (written before the store recorded paths)
                // still carry a real working copy - keep them visible as inert
                // placeholder tiles so the gallery and Discard-ALL count agree.
                if (string.IsNullOrEmpty(name))
                    name = path is { Length: > 0 } ? Path.GetFileNameWithoutExtension(path) : "Unknown card";
                result.Add((path ?? "", name, root));
            }
        }
        catch
        {
            // Listing is advisory; never throw from here.
        }
        return result;
    }

    /// <summary>How many cards currently hold a pending edit.</summary>
    public static int Count()
    {
        try
        {
            if (!Directory.Exists(StoreDir)) return 0;
            return Directory.GetFiles(StoreDir, "*.json").Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Deletes every stored pending entry at once (Edit → Discard ALL
    /// pending edits). Irreversible by design.</summary>
    public static void ClearAll()
    {
        try
        {
            if (!Directory.Exists(StoreDir)) return;
            foreach (var f in Directory.GetFiles(StoreDir, "*.json")) File.Delete(f);
            foreach (var f in Directory.GetFiles(StoreDir, "*.tmp")) File.Delete(f);
        }
        catch
        {
            // Best effort — never throw from here.
        }
    }

    /// <summary>One-time migration of the old single-file store (pending.json)
    /// into per-card files; the legacy file is deleted afterwards. Safe to call
    /// on every startup.</summary>
    public static void MigrateLegacyStore()
    {
        try
        {
            if (!File.Exists(LegacyStorePath)) return;
            var node = JsonNode.Parse(File.ReadAllText(LegacyStorePath));
            if (node?["entries"] is JsonObject entries)
            {
                Directory.CreateDirectory(StoreDir);
                foreach (var (key, value) in entries)
                {
                    if (key.Length > 0 && value is JsonObject)
                        File.WriteAllText(EntryFile(key), value.ToString(), new UTF8Encoding(false));
                }
            }
            File.Delete(LegacyStorePath);
        }
        catch
        {
            // Migration is best effort; a broken legacy file must not block startup.
        }
    }
}
