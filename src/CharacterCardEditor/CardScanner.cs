using System.IO;
using System.IO.Compression;

namespace CharacterCardEditor;

/// <summary>
/// Fast character-card detection for the Selection mode browser. Scans a
/// folder for card files without loading card payloads: PNGs are walked by
/// chunk header only (looking for a tEXt/zTXt/iTXt chunk named chara or ccv3,
/// skipping IDAT payloads with Seek), .charx just checks for a root card.json
/// entry, and .json files get a small prefix sniff.
/// </summary>
public static class CardScanner
{
    public static List<string> Scan(string dir)
    {
        var result = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            bool card = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".png"   => PngHasCardChunk(file),
                ".charx" => CharxHasCardJson(file),
                ".json"  => JsonLooksLikeCard(file),
                _        => false,
            };
            if (card) result.Add(file);
        }
        result.Sort((a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b),
                                             StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static bool PngHasCardChunk(string path)
    {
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
                        return true;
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
        string keyword = System.Text.Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : n);
        return (keyword, n);
    }

    private static bool CharxHasCardJson(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.Any(e => string.Equals(e.FullName, "card.json",
                                                      StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static bool JsonLooksLikeCard(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[16384];
            int n = fs.Read(buf, 0, buf.Length);
            string head = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            return head.Contains("\"spec\"", StringComparison.OrdinalIgnoreCase) ||
                   head.Contains("\"first_mes\"", StringComparison.OrdinalIgnoreCase) ||
                   head.Contains("\"description\"", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}