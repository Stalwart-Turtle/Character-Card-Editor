using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace CharacterCardEditor;

/// <summary>
/// Fast character-card detection for the Selection mode browser. Scans a
/// folder for card files and collects each card's display name (used by the
/// SillyTavern-style search) and last-write time (used by Newest/Oldest sort)
/// alongside the path. PNGs are walked by chunk header (skipping IDAT payloads
/// with Seek), reading the first chara/ccv3 tEXt payload to pull the name;
/// .charx reads its root card.json; .json files get a small prefix sniff plus
/// a full parse for the name.
/// </summary>
public static class CardScanner
{
    /// <summary>One discovered card file.</summary>
    public sealed record CardEntry(string Path, string Name, DateTime LastWrite);

    public static List<CardEntry> Scan(string dir)
    {
        var result = new List<CardEntry>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            string? name = null;
            bool card = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".png"   => PngScan(file, out name),
                ".charx" => CharxScan(file, out name),
                ".json"  => JsonScan(file, out name),
                _        => false,
            };
            if (card)
                result.Add(new CardEntry(file, name ?? Path.GetFileNameWithoutExtension(file),
                                         File.GetLastWriteTime(file)));
        }
        result.Sort((a, b) => string.Compare(Path.GetFileName(a.Path), Path.GetFileName(b.Path),
                                             StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static bool PngScan(string path, out string? name)
    {
        name = null;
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
                    var (keyword, consumed) = ReadKeyword(fs, len);
                    if (keyword.Equals("chara", StringComparison.OrdinalIgnoreCase) ||
                        keyword.Equals("ccv3", StringComparison.OrdinalIgnoreCase))
                    {
                        if (type == "tEXt")
                        {
                            // read the rest of the payload and try to pull the card name
                            fs.Seek(consumed, SeekOrigin.Current);
                            long rest = len - consumed;
                            if (rest > 0 && rest < 16 * 1024 * 1024)
                            {
                                var payload = new byte[rest];
                                int read = fs.Read(payload, 0, payload.Length);
                                name = NameFromBase64CardJson(payload, read);
                            }
                        }
                        return true;
                    }
                    fs.Seek(len - consumed + 4, SeekOrigin.Current);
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
    /// payload. Returns the keyword and how many body bytes were consumed (the caller
    /// skips the rest).</summary>
    private static (string Keyword, int Consumed) ReadKeyword(FileStream fs, long chunkLen)
    {
        var buf = new byte[Math.Min(chunkLen, 256)];
        int n = fs.Read(buf, 0, buf.Length);
        int nul = Array.IndexOf(buf, (byte)0, 0, n);
        string keyword = Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : n);
        return (keyword, n);
    }

    private static bool CharxScan(string path, out string? name)
    {
        name = null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, "card.json",
                                                                      StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            using var reader = new StreamReader(entry.Open());
            name = NameFromCardJson(reader.ReadToEnd());
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool JsonScan(string path, out string? name)
    {
        name = null;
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
            name = NameFromCardJson(File.ReadAllText(path));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Decodes a base64 tEXt payload (whitespace/newline tolerant, padding
    /// repaired) and extracts the card's display name.</summary>
    private static string? NameFromBase64CardJson(byte[] payload, int len)
    {
        try
        {
            string text = Encoding.UTF8.GetString(payload, 0, len);
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text)
                if (ch is not (' ' or '\r' or '\n' or '\t')) sb.Append(ch);
            string b64 = sb.ToString();
            while (b64.Length % 4 != 0) b64 += "=";
            byte[] json = Convert.FromBase64String(b64);
            return NameFromCardJson(Encoding.UTF8.GetString(json));
        }
        catch
        {
            return null;
        }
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
}