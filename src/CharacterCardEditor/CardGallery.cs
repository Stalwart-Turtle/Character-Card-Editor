using System.IO;
using System.Text;

namespace CharacterCardEditor;

/// <summary>
/// Builds the Selection-mode card gallery page: one HTML page in a WebView2
/// with a CSS grid of 2:3 tiles (6 per row at the default window width; the
/// minimum tile size is tuned so a 7th column never fits there). PNG cards
/// show their art via the cardassets.local virtual host;
/// .json/.charx cards get a placeholder tile. Double-click and right-click on
/// a tile postMessage the card path back to the app.
/// </summary>
public static class CardGallery
{
    public static string BuildPage(IReadOnlyList<string> files)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>\n");
        sb.Append("body{margin:0;background:#1e1f22;font-family:'Segoe UI',sans-serif;}\n");
        sb.Append("#grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(190px,1fr));gap:8px;padding:8px;}\n");
        sb.Append(".tile{aspect-ratio:2/3;background:#141517;border:1px solid #3c3f44;border-radius:6px;overflow:hidden;display:flex;flex-direction:column;cursor:pointer;}\n");
        sb.Append(".tile:hover{border-color:#38c6e6;box-shadow:0 0 8px rgba(56,198,230,0.5);}\n");
        sb.Append(".tile img{width:100%;flex:1;min-height:0;object-fit:contain;}\n");
        sb.Append(".ph{flex:1;display:flex;align-items:center;justify-content:center;color:#808080;font-size:13px;font-weight:600;}\n");
        sb.Append(".cap{background:#1b1c1f;color:#c6cbd1;font-size:14px;padding:3px 6px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}\n");
        sb.Append("</style></head><body><div id=\"grid\">\n");

        foreach (var file in files)
        {
            string name = Path.GetFileName(file);
            string ext = Path.GetExtension(name).ToLowerInvariant();
            sb.Append("<div class=\"tile\" data-p=\"").Append(Escape(file)).Append("\" title=\"").Append(Escape(name)).Append("\">");
            if (ext == ".png")
                sb.Append("<img src=\"https://cardassets.local/").Append(Uri.EscapeDataString(name))
                  .Append("\" loading=\"lazy\">");
            else
                sb.Append("<div class=\"ph\">").Append(Escape(ext.TrimStart('.').ToUpperInvariant())).Append("</div>");
            sb.Append("<div class=\"cap\">").Append(Escape(name)).Append("</div></div>\n");
        }

        sb.Append("</div><script>\n");
        sb.Append("function post(m){if(window.chrome&&chrome.webview)chrome.webview.postMessage(m);}\n");
        sb.Append("document.querySelectorAll('.tile').forEach(function(t){\n");
        sb.Append("t.addEventListener('dblclick',function(){post({a:'open',p:t.dataset.p});});\n");
        sb.Append("t.addEventListener('contextmenu',function(e){e.preventDefault();post({a:'ctx',p:t.dataset.p});});\n");
        sb.Append("});\n</script></body></html>");
        return sb.ToString();
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}