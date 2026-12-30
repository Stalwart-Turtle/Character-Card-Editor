using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CharacterCardEditor;

/// <summary>
/// Fast character-card detection for the Selection mode browser. Scans a
/// folder for card files and collects each card's display name (fallback
/// search + sort), its last-write time (Newest/Oldest sort) and a compact
/// JSON "record" of the fields SillyTavern's fuzzy search reads (name,
/// description, first message, creator notes, …) so the gallery page can run
/// the real fuse.js engine over them. PNGs are walked by chunk header
/// (skipping IDAT payloads with Seek); .charx reads its root card.json;
/// .json files get a small prefix sniff plus a full parse.
/// </summary>
public static class CardScanner
{
    /// <summary>One discovered card file.</summary>
    public sealed record CardEntry(string Path, string Name, DateTime AddedUtc, string SearchJson);

    /// <summary>The text fields ST's fuzzySearchCharacters scores (power-user.js).</summary>
    private static readonly string[] TextFieldKeys =
        { "description", "mes_example", "scenario", "personality", "first_mes", "creator_notes", "creator" };

    public static List<CardEntry> Scan(string dir)
    {
        var result = new List<CardEntry>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            string? name = null, record = null;
            DateTime? created = null;
            bool card = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".png"   => PngScan(file, out name, out record, out created),
                ".charx" => CharxScan(file, out name, out record, out created),
                ".json"  => JsonScan(file, out name, out record, out created),
                _        => false,
            };
            if (!card) continue;
            string stem = Path.GetFileNameWithoutExtension(file);
            // Same rule SillyTavern uses (src/endpoints/characters.js processCharacter):
            // the card's create_date if present, else the file's creation time —
            // NOT the modification time, which edits and re-saves would distort.
            result.Add(new CardEntry(file, name ?? stem,
                created ?? File.GetCreationTimeUtc(file),
                record ?? BuildRecordJson(file, name ?? stem, "")));
        }
        result.Sort((a, b) => string.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path),
                                             StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static bool PngScan(string path, out string? name, out string? record, out DateTime? created)
    {
        name = null; record = null; created = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(8, SeekOrigin.Current); // skip the 8-byte PNG signature
            long remaining = fs.Length - 8;
            while (remaining >= 8)
            {
                var head = new byte[8];
                if (fs.Read(head, 0, 8) != 8) return false;
                long len = ((long)head[0] << 24) | ((long)head[1] << 16) | ((long)head[2] << 8) | (long)head[3];
                string type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                // chunk = 4 len + 4 type + len data + 4 CRC
                if (len < 0 || len + 12 > remaining) return false; // corrupt
                if (type == "IEND") return false;
                if (type is "tEXt" or "zTXt" or "iTXt")
                {
                    var (keyword, read, keywordEnd) = ReadKeyword(fs, len);
                    if (keyword.Equals("chara", StringComparison.OrdinalIgnoreCase) ||
                        keyword.Equals("ccv3", StringComparison.OrdinalIgnoreCase))
                    {
                        if (type == "tEXt")
                        {
                            // ReadKeyword left us at bodyStart+read; step back to the
                            // payload (keyword+NUL) and read the remaining body bytes.
                            fs.Seek(keywordEnd - read, SeekOrigin.Current);
                            long rest = len - keywordEnd;
                            if (rest > 0 && rest < 16 * 1024 * 1024)
                            {
                                var payload = new byte[rest];
                                int got = fs.Read(payload, 0, payload.Length);
                                string? json = DecodeBase64Json(payload, got);
                                if (json is not null)
                                {
                                    name = NameFromCardJson(json);
                                    record = BuildRecordJson(path, name, json);
                                    created = ParseCreateDate(json);
                                }
                            }
                        }
                        return true;
                    }
                    fs.Seek(len - read + 4, SeekOrigin.Current);
                    remaining -= 12 + len;
                    continue;
                }
                fs.Seek(len + 4, SeekOrigin.Current);
                remaining -= 12 + len;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads a PNG text chunk's NUL-terminated keyword without reading the whole
    /// payload. Returns the keyword, how many bytes were read from the stream, and the
    /// keyword's byte extent in the body (keyword length + 1 for the NUL) so the caller
    /// can position on the payload.</summary>
    private static (string Keyword, int Read, int KeywordEnd) ReadKeyword(FileStream fs, long chunkLen)
    {
        var buf = new byte[Math.Min(chunkLen, 256)];
        int n = fs.Read(buf, 0, buf.Length);
        int nul = Array.IndexOf(buf, (byte)0, 0, n);
        int kwEnd = nul >= 0 ? nul + 1 : n;
        string keyword = Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : n);
        return (keyword, n, kwEnd);
    }

    private static bool CharxScan(string path, out string? name, out string? record, out DateTime? created)
    {
        name = null; record = null; created = null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, "card.json",
                                                                      StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            using var reader = new StreamReader(entry.Open());
            string json = reader.ReadToEnd();
            name = NameFromCardJson(json);
            record = BuildRecordJson(path, name, json);
            created = ParseCreateDate(json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool JsonScan(string path, out string? name, out string? record, out DateTime? created)
    {
        name = null; record = null; created = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[16384];
            int n = fs.Read(buf, 0, buf.Length);
            string head = Encoding.UTF8.GetString(buf, 0, n);
            if (!head.Contains("\"spec\"", StringComparison.OrdinalIgnoreCase) &&
                !head.Contains("\"first_mes\"", StringComparison.OrdinalIgnoreCase) &&
                !head.Contains("\"description\"", StringComparison.OrdinalIgnoreCase))
                return false;
            string json = File.ReadAllText(path);
            name = NameFromCardJson(json);
            record = BuildRecordJson(path, name, json);
            created = ParseCreateDate(json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Decodes a base64 tEXt payload (whitespace/newline tolerant, padding
    /// repaired) to UTF-8 JSON text.</summary>
    private static string? DecodeBase64Json(byte[] payload, int len)
    {
        try
        {
            string text = Encoding.UTF8.GetString(payload, 0, len);
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text)
                if (ch is not (' ' or '\r' or '\n' or '\t')) sb.Append(ch);
            string b64 = sb.ToString();
            while (b64.Length % 4 != 0) b64 += "=";
            return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>SillyTavern's per-card create_date (stamped at import), read from the
    /// card root or data{}; null when absent so the caller falls back to ctime.</summary>
    internal static DateTime? ParseCreateDate(string cardJson)
    {
        try
        {
            if (JsonNode.Parse(cardJson) is not JsonObject root) return null;
            var node = root["create_date"] ?? (root["data"] as JsonObject)?["create_date"];
            if (node is JsonValue jv && jv.TryGetValue<string>(out var s) &&
                DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
            {
                return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
            }
        }
        catch { /* fall back to ctime */ }
        return null;
    }

    /// <summary>data.name, falling back to the legacy top-level name.</summary>
    private static string? NameFromCardJson(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return null;
            var data = root["data"] as JsonObject;
            string? n = data?["name"]?.GetValue<string>() ?? root["name"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(n) ? null : n;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Compact {"path", "name", "data":{…searchable fields}} record for the
    /// fuzzy engine. Unparseable cards still get a record (name-only) so they remain
    /// searchable by name.</summary>
    internal static string BuildRecordJson(string path, string? name, string cardJson)
    {
        var rec = new JsonObject { ["path"] = path, ["name"] = name ?? "" };
        var d = new JsonObject();
        foreach (var k in TextFieldKeys) d[k] = "";
        d["tags"] = new JsonArray();
        d["alternate_greetings"] = new JsonArray();
        try
        {
            if (JsonNode.Parse(cardJson) is JsonObject root)
            {
                var data = root["data"] as JsonObject ?? root;
                foreach (var k in TextFieldKeys)
                {
                    var node = data[k];
                    if (node is JsonValue jv && jv.TryGetValue<string>(out var s)) d[k] = s;
                }
                foreach (var k in new[] { "tags", "alternate_greetings" })
                    if (data[k] is JsonArray arr) d[k] = arr.DeepClone();
            }
        }
        catch { /* keep the empty-field record */ }
        rec["data"] = d;
        return rec.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}