using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CharacterCardEditor;

/// <summary>
/// Finds media linked from a card's messages (First Message + Alternate Greetings)
/// and builds the read-only gallery page shown in Extraction mode.
/// </summary>
public static class MediaScanner
{
    public enum Kind { Image, Video, Audio }

    public sealed record Item(string Designation, string Url, Kind Kind, bool IsLocal);

    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { "png", "jpg", "jpeg", "gif", "webp", "apng", "bmp", "avif", "svg", "ico" };
    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { "mp4", "webm", "mov", "mkv", "avi" };
    private static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
        { "mp3", "ogg", "oga", "wav", "m4a", "aac", "flac", "opus" };

    // Three sources, in match order:
    //  1. markdown image  ![alt](url)   -> any URL (http(s), /img/..., img/...)
    //  2. <img src="url">              -> any URL
    //  3. bare http(s) or root-relative URL ending in a known media extension
    private static readonly Regex MediaRx = new(
        @"!\[[^\]]*\]\(\s*(?<md>[^\s)]+)\s*\)" +
        @"|<img[^>]*?\bsrc\s*=\s*[""']?(?<img>[^""'\s>]+)" +
        @"|(?<ext>(?:https?://|[\\/])[^\s<>""'\)]+?\.(?:png|jpe?g|gif|webp|apng|bmp|avif|svg|ico|mp4|webm|mov|mkv|avi|mp3|ogg|oga|wav|m4a|aac|flac|opus))(?![\w])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static Kind? KindOfExtension(string url)
    {
        string ext = Path.GetExtension(url);
        if (ext.Length == 0) return null;
        ext = ext[1..];
        if (ImageExt.Contains(ext)) return Kind.Image;
        if (VideoExt.Contains(ext)) return Kind.Video;
        if (AudioExt.Contains(ext)) return Kind.Audio;
        return null;
    }

    /// <summary>
    /// Scans messages in order (first message = "01", then each alternate greeting).
    /// Items get designations 01-01, 01-02, ... per message.
    /// </summary>
    public static List<Item> Scan(IReadOnlyList<string> messages)
    {
        var items = new List<Item>();
        for (int m = 0; m < messages.Count; m++)
            Collect(messages[m], items, n => $"{m + 1:00}-{n:00}");
        return items;
    }

    /// <summary>
    /// Scans the Creator's Notes (often HTML with linked media). Items get
    /// designations CN-01, CN-02, ... in order of appearance.
    /// </summary>
    public static List<Item> ScanCreatorNotes(string? notes)
    {
        var items = new List<Item>();
        Collect(notes, items, n => $"CN-{n:00}");
        return items;
    }

    /// <summary>Shared matcher: every linked image/video/audio in one text blob.</summary>
    private static void Collect(string? text, List<Item> items, Func<int, string> designate)
    {
        int n = 0;
        foreach (Match match in MediaRx.Matches(text ?? ""))
        {
            string? url = match.Groups["md"].Success ? match.Groups["md"].Value
                        : match.Groups["img"].Success ? match.Groups["img"].Value
                        : match.Groups["ext"].Value;
            if (string.IsNullOrWhiteSpace(url)) continue;
            // data: URIs are self-contained, not linked media; protocol-relative
            // URLs belong to a CDN, not the ST install.
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("//", StringComparison.Ordinal)) continue;
            bool isLocal = !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                           !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            // markdown-embedded / <img> links default to image; bare URLs always
            // carry a known media extension.
            Kind kind = KindOfExtension(url) ?? Kind.Image;
            items.Add(new Item(designate(++n), url, kind, isLocal));
        }
    }

    /// <summary>
    /// Gallery page for the WebView2: square tiles (3 per row at the default window
    /// size, more when wider), media letterboxed (never cropped), designation under
    /// each tile. Animated images animate natively; videos show their first frame
    /// (src#t=0.1) with a play overlay that starts playback on click; audio shows
    /// a music note.
    /// </summary>
    public static string BuildGalleryPage(IReadOnlyList<Item> items, Func<string, string>? resolveUrl = null)
    {
        var cells = new StringBuilder();
        foreach (var it in items)
        {
            string url = WebUtility.HtmlEncode(resolveUrl?.Invoke(it.Url) ?? it.Url);
            string inner = it.Kind switch
            {
                Kind.Video => $"<div class=\"vwrap\"><video src=\"{url}#t=0.1\" preload=\"metadata\" muted playsinline></video><div class=\"play\">▶</div></div>",
                Kind.Audio => "<span class=\"note\">♪</span>",
                _ => $"<img src=\"{url}\" alt=\"\" loading=\"lazy\"/>",
            };
            cells.Append(
                $"<div class=\"cell\"><div class=\"box\">{inner}</div>" +
                $"<div class=\"label\">{it.Designation}</div></div>");
        }

        return $$"""
        <!DOCTYPE html>
        <html><head><meta charset="utf-8"><style>
          body { margin:0; background:#11131B; color:#DDD; font-family:'Segoe UI', system-ui, sans-serif; }
          ::-webkit-scrollbar{width:8px;height:8px}
          ::-webkit-scrollbar-track{background:transparent}
          ::-webkit-scrollbar-thumb{background:#3A3F52;border-radius:4px}
          ::-webkit-scrollbar-thumb:hover{background:#4A5068}

          /* 280px min tile + 14px gap: exactly 3 tiles per row in the default
             1280x820 window, more columns when maximized/resized larger */
          .grid { display:grid; grid-template-columns:repeat(auto-fill, minmax(280px, 1fr)); gap:14px; padding:14px; }
          .cell { display:flex; flex-direction:column; min-width:0; }
          .box { aspect-ratio:1/1; background:#141517; border:1px solid #3C3F44; border-radius:6px;
                 display:flex; align-items:center; justify-content:center; overflow:hidden; position:relative; }
          .box img, .box video { max-width:100%; max-height:100%; object-fit:contain; }
          .vwrap { width:100%; height:100%; display:flex; align-items:center; justify-content:center; cursor:pointer; }
          .play { position:absolute; left:50%; top:50%; transform:translate(-50%,-50%); width:56px; height:56px;
                  border-radius:50%; background:rgba(0,0,0,.55); border:2px solid #DDD; color:#DDD;
                  display:flex; align-items:center; justify-content:center; font-size:20px; pointer-events:none; }
          .note { font-size:64px; color:#8A8D91; }
          .label { text-align:center; color:#C9CCD1; margin-top:6px; font-size:13px; font-family:Consolas, monospace; }
        </style></head>
        <body>
        <div class="grid">{{cells}}</div>
        <script>
          document.querySelectorAll('.vwrap').forEach(function (w) {
            w.addEventListener('click', function () {
              var v = w.querySelector('video'); if (!v || v.controls) return;
              v.controls = true; v.play();
              var p = w.querySelector('.play'); if (p) p.style.display = 'none';
            });
          });
        </script>
        </body></html>
        """;
    }
}