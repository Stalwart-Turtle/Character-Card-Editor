using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CharacterCardEditor.Card;

/// <summary>Container a card was loaded from.</summary>
public enum CardFormat { Png, Charx, Json }

public sealed record CardChunk(string Keyword, byte[] Payload);

/// <summary>
/// A loaded character card: the JSON node tree, plus every byte we need to
/// write the file back out without losing anything the card carries.
/// </summary>
public sealed class CardDocument
{
    public CardFormat Format { get; set; } = CardFormat.Png;

    /// <summary>Card JSON (TavernCardV2 or CharacterCardV3).</summary>
    public JsonNode Root { get; set; } = new JsonObject();

    /// <summary>Original card chunks from the PNG, in file order.</summary>
    public List<CardChunk> Chunks { get; set; } = new();

    /// <summary>All non-image PNG chunks in file order (so we can preserve them).</summary>
    public List<PngChunk> AllChunks { get; set; } = new();

    public byte[] ImageData { get; set; } = Array.Empty<byte>();
    public string SourcePath { get; set; } = "";

    /// <summary>True when the container actually carries PNG image data.</summary>
    public bool HasImage => AllChunks.Any(c => c.Type == "IHDR");

    // --- spec helpers -------------------------------------------------------

    public JsonObject Data => Root is JsonObject o && o["data"] is JsonObject d ? d : Root as JsonObject ?? new JsonObject();

    public string Spec => Text(Root?["spec"]);
    public bool IsV3 => Spec.Equals("chara_card_v3", StringComparison.OrdinalIgnoreCase);
    public bool IsV2 => Spec.Equals("chara_card_v2", StringComparison.OrdinalIgnoreCase);
    public bool IsFlatV1 => Root is JsonObject && Root["spec"] == null && Root["data"] == null;

    public string SpecVersion
    {
        get
        {
            var v = Text(Root?["spec_version"]);
            return string.IsNullOrEmpty(v) ? (IsV3 ? "3.0" : IsV2 ? "2.0" : "?") : v;
        }
    }

    public string DisplayName =>
        !string.IsNullOrEmpty(Text(Data["nickname"])) ? Text(Data["nickname"]) : Text(Data["name"]);

    public static string Text(JsonNode? node) =>
        node is null ? "" : node is JsonValue v && v.TryGetValue(out string? s) ? s : node.ToString();

    // --- chunk keyword rules ------------------------------------------------

    public const string CharaKeyword = "chara";
    public const string V3Keyword = "ccv3";

    /// <summary>The tEXt keyword this card's primary payload belongs in.</summary>
    public string PrimaryKeyword => IsV3 ? V3Keyword : CharaKeyword;

    /// <summary>Chunk keywords that carry card data (v2 'chara', v3 'ccv3').</summary>
    public static readonly string[] CardKeywords = { CharaKeyword, V3Keyword };

    public static bool IsCardKeyword(string keyword) =>
        CardKeywords.Contains(keyword, StringComparer.Ordinal);

    public static readonly string AssetPrefix = "chara-ext-asset_:";
}

/// <summary>One PNG chunk, kept verbatim so unknown chunks survive a save.</summary>
public sealed class PngChunk
{
    public string Type { get; set; } = "";
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public bool IsText => Type == "tEXt";
}

/// <summary>Reads and writes the three card container types: PNG, CHARX, JSON.</summary>
public static class CardFile
{
    public static readonly string[] OpenFilters =
        { "Character cards (*.png;*.charx;*.json)|*.png;*.charx;*.json|All files (*.*)|*.*" };

    public static readonly string[] SaveFilters =
        {
            "PNG card (*.png)|*.png",
            "CHARX card (*.charx)|*.charx",
            "Plain JSON (*.json)|*.json",
        };

    public static bool LooksLikePng(byte[] head) =>
        head.Length >= 8 &&
        head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47 &&
        head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A;

    public static CardDocument Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (LooksLikePng(bytes)) return LoadPng(path, bytes);
        if (path.EndsWith(".charx", StringComparison.OrdinalIgnoreCase)) return LoadCharx(path, bytes);
        return LoadJson(path, bytes);
    }

    /// <summary>Minimal fresh card for the 'New Character Card' flow: only the
    /// name is filled, every other field at its spec default (empty string /
    /// empty array / empty extensions). v3 adds the v3-typical fields
    /// (group_only_greetings, source, creation/modification dates).</summary>
    public static JsonNode NewCardRoot(bool v3, string name)
    {
        var data = new JsonObject
        {
            ["name"] = name,
            ["description"] = "",
            ["personality"] = "",
            ["scenario"] = "",
            ["first_mes"] = "",
            ["mes_example"] = "",
            ["creator_notes"] = "",
            ["system_prompt"] = "",
            ["post_history_instructions"] = "",
            ["tags"] = new JsonArray(),
            ["alternate_greetings"] = new JsonArray(),
            ["creator"] = "",
            ["character_version"] = "",
            ["extensions"] = new JsonObject(),
        };
        var root = new JsonObject
        {
            ["spec"] = v3 ? "chara_card_v3" : "chara_card_v2",
            ["spec_version"] = v3 ? "3.0" : "2.0",
            ["data"] = data,
        };
        if (v3)
        {
            data["group_only_greetings"] = new JsonArray();
            data["source"] = new JsonArray();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            data["creation_date"] = now;
            data["modification_date"] = now;
        }
        return root;
    }

    /// <summary>Reads a plain image PNG — no card chunk required — and returns
    /// its image chunks (IHDR/IDAT). Used when an avatar image is picked for a
    /// brand-new card: the JSON side is generated, so only the pixels matter.</summary>
    public static List<PngChunk> ReadImageChunks(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 8 || !bytes.AsSpan(0, 8).SequenceEqual(
                new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            throw new InvalidDataException("The selected file is not a PNG image.");

        var chunks = new List<PngChunk>();
        var pos = 8;
        while (pos + 8 <= bytes.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
            var bodyStart = pos + 8;
            if (len < 0 || bodyStart + len + 4 > bytes.Length) break;
            if (type == "IHDR" || type == "IDAT")
                chunks.Add(new PngChunk { Type = type, Body = bytes[bodyStart..(bodyStart + len)] });
            pos = bodyStart + len + 4; // skip CRC
        }
        if (!chunks.Any(c => c.Type == "IHDR"))
            throw new InvalidDataException("The selected file is not a readable PNG image.");
        return chunks;
    }

    // --- PNG ----------------------------------------------------------------

    public static CardDocument LoadPng(string path, byte[] bytes)
    {
        var doc = new CardDocument { Format = CardFormat.Png, SourcePath = path };
        var pos = 8;
        while (pos + 8 <= bytes.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
            var bodyStart = pos + 8;
            if (bodyStart + len + 4 > bytes.Length) break;
            var body = bytes[bodyStart..(bodyStart + len)];

            if (type == "IEND")
            {
                doc.AllChunks.Add(new PngChunk { Type = type, Body = body });
                break;
            }

            if (type is "IHDR" or "IDAT")
            {
                doc.AllChunks.Add(new PngChunk { Type = type, Body = body });
            }
            else if (type is "tEXt" or "iTXt" or "zTXt")
            {
                var parsed = TryParseTextChunk(type, body);
                if (parsed is { } p)
                {
                    // normalize zTXt/iTXt to plain tEXt on rebuild; keep payload-only raw
                    doc.AllChunks.Add(new PngChunk { Type = "tEXt", Body = p.NewBody });
                    if (CardDocument.IsCardKeyword(p.Keyword) && !string.IsNullOrEmpty(p.Text))
                        doc.Chunks.Add(new CardChunk(p.Keyword, System.Text.Encoding.UTF8.GetBytes(p.Text)));
                }
                else
                {
                    doc.AllChunks.Add(new PngChunk { Type = type, Body = body });
                }
            }
            else
            {
                doc.AllChunks.Add(new PngChunk { Type = type, Body = body });
            }

            pos = bodyStart + len + 4; // skip CRC
        }

        // Prefer ccv3 over chara when both exist (v3 spec: SHOULD use ccv3).
        var primary = doc.Chunks.FirstOrDefault(c => c.Keyword == CardDocument.V3Keyword)
                      ?? doc.Chunks.FirstOrDefault();
        if (primary is null) throw new InvalidDataException("No card data found in PNG.");

        doc.Root = CardFile.DecodeCard(System.Text.Encoding.UTF8.GetString(primary.Payload));
        return doc;
    }

    private static (string Keyword, string Text, byte[] NewBody)? TryParseTextChunk(string type, byte[] body)
    {
        if (type == "zTXt")
        {
            // keyword \0 compression-flag deflate-data
            var z = Array.IndexOf(body, (byte)0);
            if (z < 0) return null;
            var kw = Encoding.ASCII.GetString(body, 0, z);
            try
            {
                using var ms = new MemoryStream(body[(z + 2)..]);
                using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                ds.CopyTo(outMs);
                var text = Encoding.UTF8.GetString(outMs.ToArray());
                return (kw, text, TextBody(kw, text));
            }
            catch { return null; }
        }

        if (type == "iTXt")
        {
            // keyword \0 compressed-flag method lang \0 translated \0 text
            var z = Array.IndexOf(body, (byte)0);
            if (z < 0) return null;
            var kw = Encoding.ASCII.GetString(body, 0, z);
            var rest = body[(z + 1)..];
            if (rest.Length < 2) return null;
            var compressed = rest[0] == 1;
            var p = 2;
            // skip lang and translated (both NUL-terminated)
            for (var skip = 0; skip < 2; skip++)
            {
                var n = Array.IndexOf(rest, (byte)0, p);
                if (n < 0) return null;
                p += n + 1;
            }
            if (p > rest.Length) return null;
            var textBytes = rest[p..];
            if (compressed)
            {
                try
                {
                    using var ms = new MemoryStream(textBytes);
                    using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                    using var outMs = new MemoryStream();
                    ds.CopyTo(outMs);
                    textBytes = outMs.ToArray();
                }
                catch { return null; }
            }
            var text = Encoding.UTF8.GetString(textBytes);
            return (kw, text, TextBody(kw, text));
        }

        var nul = Array.IndexOf(body, (byte)0);
        if (nul < 0) return null;
        var keyword = Encoding.ASCII.GetString(body, 0, nul);
        var payload = Encoding.UTF8.GetString(body, nul + 1, body.Length - nul - 1);
        return (keyword, payload, body);
    }

    /// <summary>
    /// Rebuilds a complete, valid PNG (signature + IHDR/IDAT via WriteChunk + IEND) for
    /// preview display. Chunks must go through WriteChunk so every chunk gets its CRC —
    /// a CRC-less stream is rejected outright by WPF's image decoder.
    /// </summary>
    public static byte[] BuildPreviewPng(CardDocument doc)
    {
        var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach (var c in doc.AllChunks)
            if (c.Type is "IHDR" or "IDAT")
                WriteChunk(ms, c.Type, c.Body);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] TextBody(string keyword, string payload)
    {
        var kw = Encoding.ASCII.GetBytes(keyword);
        var text = Encoding.UTF8.GetBytes(payload);
        var result = new byte[kw.Length + 1 + text.Length];
        Buffer.BlockCopy(kw, 0, result, 0, kw.Length);
        result[kw.Length] = 0;
        text.CopyTo(result, kw.Length + 1);
        return result;
    }

    /// <summary>Rebuilds the PNG file, replacing card chunks with the doc's JSON.</summary>
    public static void SavePng(CardDocument doc, string path, bool backfill)
    {
        EnsureV3Mandatory(doc);
        var outMs = new MemoryStream();
        outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var written = false;
        foreach (var chunk in doc.AllChunks)
        {
            if (chunk.Type == "IEND") continue;

            if (chunk.IsText && ExtractKeyword(chunk.Body) is { } kw && CardDocument.IsCardKeyword(kw))
            {
                if (written) continue; // drop duplicates of the primary keyword
                WriteChunk(outMs, "tEXt", TextChunkBody(doc.PrimaryKeyword, EncodeCard(doc.Root)));
                if (backfill && doc.PrimaryKeyword == CardDocument.V3Keyword)
                    WriteChunk(outMs, "tEXt", TextChunkBody(CardDocument.CharaKeyword,
                        EncodeCard(Backfill(doc.Root))));
                written = true;
                continue;
            }

            WriteChunk(outMs, chunk.Type, chunk.Body);
        }

        if (!written)
        {
            WriteChunk(outMs, "tEXt", TextChunkBody(doc.PrimaryKeyword, EncodeCard(doc.Root)));
            if (backfill && doc.PrimaryKeyword == CardDocument.V3Keyword)
                WriteChunk(outMs, "tEXt", TextChunkBody(CardDocument.CharaKeyword,
                    EncodeCard(Backfill(doc.Root))));
        }

        WriteChunk(outMs, "IEND", []);
        File.WriteAllBytes(path, outMs.ToArray());
    }

    private static byte[] TextChunkBody(string keyword, string payload)
    {
        var kw = Encoding.ASCII.GetBytes(keyword);
        var body = new byte[kw.Length + 1 + payload.Length];
        Buffer.BlockCopy(kw, 0, body, 0, kw.Length);
        body[kw.Length] = 0;
        Encoding.UTF8.GetBytes(payload).CopyTo(body, kw.Length + 1);
        return body;
    }

    private static void WriteChunk(Stream s, string type, byte[] body)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(body);
        // CRC over type+body computed in two seeded passes — never buffer the
        // whole body on the stack (multi-MB IDAT chunks overflow the thread stack).
        Span<byte> crc = stackalloc byte[4];
        uint internalCrc = Crc32Core(t, 0xFFFFFFFF);
        internalCrc = Crc32Core(body, internalCrc);
        BinaryPrimitives.WriteInt32BigEndian(crc, (int)(~internalCrc));
        s.Write(crc);
    }

    /// <summary>
    /// Raw CRC-32 state over <paramref name="data"/>. Pass 0xFFFFFFFF to start a fresh
    /// computation, or the previous result to continue across the next byte run
    /// (type bytes, then body bytes) without copying it into one buffer.
    /// </summary>
    private static uint Crc32Core(ReadOnlySpan<byte> data, uint state)
    {
        var crc = state;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return crc;
    }

    public static string? ExtractKeyword(byte[] textBody)
    {
        var nul = Array.IndexOf(textBody, (byte)0);
        return nul < 0 ? null : Encoding.ASCII.GetString(textBody, 0, nul);
    }

    public static string EncodeCard(JsonNode root)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
               {
                   Indented = false,
                   Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            root.WriteTo(writer);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    public static JsonNode DecodeCard(string base64)
    {
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(NormalizeBase64(base64)));
        return JsonNode.Parse(json) ?? throw new InvalidDataException("Empty card JSON.");
    }

    public static string NormalizeBase64(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        var str = sb.ToString();
        while (str.Length % 4 != 0) str += "=";
        return str;
    }

    // --- CHARX --------------------------------------------------------------

    public static CardDocument LoadCharx(string path, byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.Equals("card.json", StringComparison.OrdinalIgnoreCase));
        if (entry is null) throw new InvalidDataException("CHARX is missing card.json at its root.");
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
        var doc = new CardDocument
        {
            Format = CardFormat.Charx,
            Root = JsonNode.Parse(sr.ReadToEnd())!,
            SourcePath = path,
        };
        doc.Chunks.Add(new CardChunk("card.json", File.ReadAllBytes(path)));
        return doc;
    }

    public static void SaveCharx(CardDocument doc, string path)
    {
        EnsureV3Mandatory(doc);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("card.json", CompressionLevel.Optimal);
        using var es = entry.Open();
        var json = Encoding.UTF8.GetBytes(doc.Root.ToJsonString(
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        es.Write(json);
    }

    // --- JSON ---------------------------------------------------------------

    public static CardDocument LoadJson(string path, byte[] bytes)
    {
        // strip UTF-8 BOM if present
        var off = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var doc = new CardDocument
        {
            Format = CardFormat.Json,
            Root = JsonNode.Parse(Encoding.UTF8.GetString(bytes, off, bytes.Length - off))! ?? new JsonObject(),
            SourcePath = path,
        };
        doc.Chunks.Add(new CardChunk("card.json", bytes));
        return doc;
    }

    public static void SaveJson(CardDocument doc, string path)
    {
        EnsureV3Mandatory(doc);
        var json = doc.Root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(path, json, new UTF8Encoding(false)); // no BOM — JSON parsers choke on it
    }

    // --- backfill -----------------------------------------------------------

    /// <summary>v3 cards MUST carry group_only_greetings; add it if missing so saves stay conformant.</summary>
    public static void EnsureV3Mandatory(CardDocument doc)
    {
        if (!doc.IsV3) return;
        var data = doc.Data;
        if (data["group_only_greetings"] is not JsonArray) data["group_only_greetings"] = new JsonArray();
        if (data["tags"] is null) data["tags"] = new JsonArray();
        if (data["alternate_greetings"] is null) data["alternate_greetings"] = new JsonArray();
    }

    /// <summary>Builds a TavernCardV2 view of a v3 card for 'chara' backfill.</summary>
    public static JsonNode Backfill(JsonNode v3root)
    {
        if (v3root is not JsonObject o) return v3root.DeepClone();
        var clone = (JsonObject)o.DeepClone();
        clone["spec"] = "chara_card_v2";
        clone["spec_version"] = "2.0";
        if (clone["data"] is not JsonObject d) return clone;

        // Hybrid cards carry v1-era top-level fields beside data{}. The v2
        // envelope is spec/spec_version/data only: dropping the duplicates
        // keeps ST's v2 loader from comparing two layers that may disagree
        // (e.g. after media localization rewrote data{} but not the legacy
        // top-level copies) and from printing 'Spec v2 data mismatch' noise.
        foreach (var kv in clone.ToList())
            if (kv.Key is not ("spec" or "spec_version" or "data"))
                clone.Remove(kv.Key);

        // v3-only fields go to extensions.ccv3 so nothing is destroyed.
        var v3only = new[] { "assets", "nickname", "creator_notes_multilingual", "source",
                             "group_only_greetings", "creation_date", "modification_date" };
        var stash = new JsonObject();
        foreach (var k in v3only)
            if (d[k] is not null) { stash[k] = d[k]?.DeepClone(); d[k] = null; }
        if (stash.Count > 0)
        {
            var ext = d["extensions"] as JsonObject ?? new JsonObject();
            d["extensions"] = ext;
            ext["ccv3"] = stash;
        }
        d["creator_notes"] ??= "";
        d["creator_notes"] = "This card is a V3 card loaded as V2. Some fields may be lost.\n" + CardDocument.Text(d["creator_notes"]);
        return clone;
    }

    /// <summary>Hybrid cards carry v1-era top-level mirrors of the data{} fields
    /// (name, first_mes, ...) beside the authoritative data object. Every
    /// consumer treats data{} as authoritative — SillyTavern's readFromV2 even
    /// overwrites the mirrors with the data values in memory — but when the app
    /// rewrites data{} (field edits, Raw JSON bulk replaces, media localization)
    /// the mirrors desync and ST logs 'Spec v2 data mismatch with Spec v1'
    /// warnings, printing the whole field content. Re-sync the mirrors from
    /// data{} on every save so app-written cards never carry the inconsistency.
    /// Fields are only touched when BOTH layers carry the key; clean-envelope
    /// cards are unaffected.</summary>
    /// <summary>The card spec declares name/description/personality/scenario/
    /// first_mes/mes_example mandatory, defaulting to the empty string. Sloppy
    /// cards omit some of these keys entirely, and SillyTavern's v2 loader logs
    /// 'Spec v2 data missing for unknown field: X' for each omission (an empty
    /// string is fine; an absent key is not). Fill the gaps on save so
    /// app-written cards never trigger that noise.</summary>
    public static void EnsureRequiredTextFields(JsonNode root)
    {
        if (root is not JsonObject o || o["data"] is not JsonObject d) return;
        foreach (var k in new[]
        {
            "name", "description", "personality", "scenario",
            "first_mes", "mes_example",
        })
        {
            if (d[k] is null) d[k] = "";
        }
    }

    public static void SyncLegacyMirrors(JsonNode root)
    {
        if (root is not JsonObject o || o["data"] is not JsonObject d) return;
        foreach (var k in new[]
        {
            "name", "description", "personality", "scenario", "first_mes",
            "mes_example", "creator_notes", "tags", "alternate_greetings",
        })
        {
            if (o[k] is not null && d[k] is not null)
                o[k] = d[k]?.DeepClone();
        }
    }
}