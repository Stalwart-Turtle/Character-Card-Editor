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
    public static string BuildPage(IReadOnlyList<string> files, HashSet<string>? pendingPaths = null,
                                   Dictionary<string, string>? dirToHost = null,
                                   Dictionary<string, string>? displayNames = null)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>\n");
        sb.Append("body{margin:0;background:#11131B;font-family:'Segoe UI',sans-serif;}\n");
        sb.Append("::-webkit-scrollbar{width:8px;height:8px}\n"
                + "::-webkit-scrollbar-track{background:transparent}\n"
                + "::-webkit-scrollbar-thumb{background:#3A3F52;border-radius:4px}\n"
                + "::-webkit-scrollbar-thumb:hover{background:#4A5068}\n");
        sb.Append("#grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(190px,1fr));gap:8px;padding:8px;}\n");
        sb.Append(".tile{aspect-ratio:2/3;background:#141517;border:1px solid #3c3f44;border-radius:6px;overflow:hidden;display:flex;flex-direction:column;cursor:pointer;}\n");
        sb.Append(".tile:hover{border-color:#38c6e6;box-shadow:0 0 8px rgba(56,198,230,0.5);}\n");
        sb.Append(".tile.pend{border:2px solid #ffd23f;box-shadow:0 0 7px rgba(255,210,63,0.45);}\n");
        // Hover highlight wins over the pending-edit border.
        sb.Append(".tile.pend:hover{border-color:#38c6e6;box-shadow:0 0 8px rgba(56,198,230,0.5);}\n");
        sb.Append(".tile img{width:100%;flex:1;min-height:0;object-fit:contain;}\n");
        sb.Append(".ph{flex:1;display:flex;align-items:center;justify-content:center;color:#808080;font-size:13px;font-weight:600;}\n");
        sb.Append(".cap{background:#1b1c1f;color:#c6cbd1;font-size:14px;padding:3px 6px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}\n");
        sb.Append("#tip{position:fixed;display:none;background:#191C27;color:#E8EAF4;\n"
                + "border:1px solid #34394A;border-radius:4px;padding:5px 8px;font-size:12px;\n"
                + "pointer-events:none;z-index:9;max-width:340px;}\n");
        sb.Append("</style></head><body><div id=\"tip\"></div><div id=\"grid\">\n");

        foreach (var file in files)
        {
            bool legacy = file.Length == 0;
            string name = legacy
                ? (displayNames is not null && displayNames.TryGetValue(file, out var dn) && dn.Length > 0 ? dn : "Unknown card")
                : Path.GetFileName(file);
            string ext = Path.GetExtension(name).ToLowerInvariant();
            bool pend = pendingPaths is not null && pendingPaths.Contains(file);
            sb.Append("<div class=\"").Append(pend ? "tile pend" : "tile")
              .Append("\" data-p=\"").Append(Escape(file)).Append("\" data-tip=\"")
              .Append(Escape(legacy ? name + " - legacy working copy, no source path recorded (inert)" : name)).Append("\">");
            if (legacy)
                sb.Append("<div class=\"ph\">?</div>");
            else if (ext == ".png")
            {
                // Cards outside the browsed folder are served through their own
                // virtual-host mapping (the pending filter can span directories).
                string host = dirToHost is not null &&
                              dirToHost.TryGetValue(Path.GetFullPath(Path.GetDirectoryName(file) ?? "").TrimEnd('\\', '/'), out var h)
                    ? h : "cardassets.local";
                sb.Append("<img src=\"https://").Append(host).Append('/')
                  .Append(Uri.EscapeDataString(name)).Append("\" loading=\"lazy\">");
            }
            else
                sb.Append("<div class=\"ph\">").Append(Escape(ext.TrimStart('.').ToUpperInvariant())).Append("</div>");
            sb.Append("<div class=\"cap\">").Append(Escape(name)).Append("</div></div>\n");
        }

        sb.Append("</div><script>\n");
        sb.Append("function post(m){if(window.chrome&&chrome.webview)chrome.webview.postMessage(m);}\n");
        sb.Append("document.querySelectorAll('.tile').forEach(function(t){\n");
        sb.Append("t.addEventListener('dblclick',function(){post({a:'open',p:t.dataset.p});});\n");
        sb.Append("t.addEventListener('contextmenu',function(e){e.preventDefault();post({a:'ctx',p:t.dataset.p});});\n");
        sb.Append("});\n");
        // Dark custom tooltip (the native title= tooltip renders light).
        sb.Append("var tip=document.getElementById('tip');\n");
        sb.Append("document.addEventListener('mousemove',function(e){var t=e.target.closest('.tile');if(t){tip.textContent=t.dataset.tip;tip.style.display='block';var w=tip.offsetWidth;tip.style.left=Math.max(4,Math.min(e.clientX+14,innerWidth-w-8))+'px';tip.style.top=(e.clientY+18)+'px';}else{tip.style.display='none';}});\n");
        sb.Append(SearchEngineScript());
        sb.Append("</script></body></html>");
        return sb.ToString();
    }

    /// <summary>Runs the same fuse.js engine (vendored, v7.1.0 — the version ST
    /// bundles) with ST's exact fuzzySearchCharacters configuration. The app pushes
    /// per-card records in chunks via __addRecs, then __buildFuse indexes them;
    /// __doSearch(term) returns {ready, paths} in relevance order.</summary>
    private static string SearchEngineScript()
    {
        // Defensively neutralize any '</script' sequence inside the vendored bundle.
        string fuse = LoadFuse().Replace("</script", "<\\/script");
        return """

window.__searchReady = false; window.__recs = []; window.__fuse = null;
(function(){
var module = { exports: {} }, exports = module.exports;
""" + fuse + """
var __Fuse = module.exports.Fuse || module.exports.default || module.exports;
window.__addRecs = function(chunk){
  try { var arr = JSON.parse(chunk); for (var i = 0; i < arr.length; i++) window.__recs.push(arr[i]); }
  catch (err) { window.__searchErr = String(err); }
};
window.__buildFuse = function(){
  try {
    window.__fuse = new __Fuse(window.__recs, {
      keys: [
        { name: 'data.name', weight: 20 },
        { name: 'data.description', weight: 3 },
        { name: 'data.mes_example', weight: 3 },
        { name: 'data.scenario', weight: 2 },
        { name: 'data.personality', weight: 2 },
        { name: 'data.first_mes', weight: 2 },
        { name: 'data.creator_notes', weight: 2 },
        { name: 'data.creator', weight: 1 },
        { name: 'data.tags', weight: 1 },
        { name: 'data.alternate_greetings', weight: 1 }
      ],
      includeScore: true, ignoreLocation: true, useExtendedSearch: true, threshold: 0.2
    });
    window.__searchReady = true;
    post({ a: 'fuzzyready', n: window.__recs.length });
  } catch (err) { window.__searchErr = String(err); post({ a: 'fuzzyerr', e: String(err) }); }
};
window.__doSearch = function(term){
  if (!window.__fuse) return JSON.stringify({ ready: false, paths: [], total: window.__recs.length });
  try {
    var res = window.__fuse.search(term);
    return JSON.stringify({ ready: true, n: res.length, total: window.__recs.length,
      paths: res.map(function(r){ return r.item.path; }) });
  } catch (err) { return JSON.stringify({ ready: false, paths: [], err: String(err) }); }
};
})();
""";
    }

    private static string LoadFuse()
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        string name = Array.Find(asm.GetManifestResourceNames(),
            n => n.EndsWith("fuse.min.js", System.StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("fuse.min.js resource not embedded");
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}