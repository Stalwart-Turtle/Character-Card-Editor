using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CharacterCardEditor;

/// <summary>
/// Builds a read-only preview page that renders message text (First Message,
/// greetings) the way SillyTavern does: macros substituted, then the same
/// Showdown converter with the same options ST configures in
/// public/script.js (reloadMarkdownProcessor), inside a WebView2.
/// showdown.min.js 2.1.0 and purify.min.js (DOMPurify) are vendored from ST's
/// node_modules (MIT, see Assets/*-LICENSE.txt) so the markdown behaviour and
/// the sanitization step match ST exactly.
/// </summary>
public static class STRenderer
{
    private static string? _showdownJs;
    private static string? _purifyJs;

    private static string LoadResource(string suffix)
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames()
            .First(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string ShowdownJs => _showdownJs ??= LoadResource("showdown.min.js");
    public static string PurifyJs => _purifyJs ??= LoadResource("purify.min.js");

    /// <summary>
    /// Substitutes the macros a card preview can meaningfully resolve:
    /// {{char}}/&lt;char&gt;/&lt;bot&gt;, {{user}}/&lt;user&gt;, and the
    /// Character Card Spec curly-brace set (random, pick, roll, reverse,
    /// //, comment, hidden_key). Case-insensitive, per spec.
    /// </summary>
    public static string SubstituteMacros(string text, string charName, string userName)
    {
        text = Regex.Replace(text, @"\{\{\s*char\s*\}\}|<char>|<bot>",
            charName.Replace("$", "$$"), RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*user\s*\}\}|<user>",
            userName.Replace("$", "$$"), RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"\{\{\s*(?:random|pick)\s*:\s*([^}]*)\}\}",
            m => { var opts = SplitArgs(m.Groups[1].Value); return opts[Random.Shared.Next(opts.Count)]; },
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*roll\s*:\s*(?:d)?(\d+)\s*\}\}",
            m => { var n = Math.Max(1, int.Parse(m.Groups[1].Value)); return Random.Shared.Next(1, n + 1).ToString(); },
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*reverse\s*:\s*([^}]*)\}\}",
            m => new string(m.Groups[1].Value.Reverse().ToArray()), RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*//[^}]*\}\}", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*(?:comment|hidden_key)\s*:[^}]*\}\}", "", RegexOptions.IgnoreCase);
        return text;
    }

    /// <summary>Comma-split with backslash-escaped commas honoured (spec CBS).</summary>
    private static List<string> SplitArgs(string raw)
    {
        var parts = Regex.Split(raw, @"(?<!\\),").Select(s => s.Replace(@"\,", ",")).ToList();
        return parts.Count == 0 ? [""] : parts;
    }

    /// <summary>
    /// Full self-contained HTML document: ST-style dark chat styling plus the
    /// vendored Showdown run. Raw &lt;script&gt; blocks are stripped from the
    /// card text first (ST sanitizes with DOMPurify; we simply never run it).
    /// </summary>
    private static readonly Regex LocalLinkRx = new(
        @"(!\[[^\]]*\]\(\s*)(?<u>[^\s)]+)(\s*\))|(<img[^>]*?\bsrc\s*=\s*[""']?)(?<u2>[^""'\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Rewrites non-http(s) link targets (root-relative or relative
    /// paths, e.g. /img/... or img/cardassets/...) through <paramref name="map"/>
    /// so localized cards' media can resolve against the SillyTavern install.
    /// If the map is the identity, the text is unchanged.</summary>
    public static string RewriteLocalUrls(string text, Func<string, string> map)
    {
        return LocalLinkRx.Replace(text, m =>
        {
            // Numbering-independent: rebuild prefix/suffix from the match span
            // around the captured URL (group indices shifted on us once).
            var uc = m.Groups["u"];
            if (uc.Success)
            {
                string u = uc.Value;
                if (!IsLocalTarget(u)) return m.Value;
                int uOff = uc.Index - m.Index;
                return m.Value.Substring(0, uOff)
                     + map(u)
                     + m.Value.Substring(uOff + u.Length);
            }
            var uc2 = m.Groups["u2"];
            string u2v = uc2.Value;
            if (!IsLocalTarget(u2v)) return m.Value;
            int off2 = uc2.Index - m.Index;
            return m.Value.Substring(0, off2) + map(u2v);
        });
    }

    private static bool IsLocalTarget(string url) =>
        !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
        !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
        !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
        !url.StartsWith("#", StringComparison.Ordinal) &&
        !url.StartsWith("//", StringComparison.Ordinal);

    public static string BuildPage(string rawText, string charName)
    {
        var md = SubstituteMacros(rawText, charName, "User");
        md = Regex.Replace(md, @"<script[^>]*>[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
        var jsText = JsonSerializer.Serialize(md);

        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <style>
              body { background:#11131B; color:#DDDDDD; margin:0;
              ::-webkit-scrollbar{width:8px;height:8px}
              ::-webkit-scrollbar-track{background:transparent}
              ::-webkit-scrollbar-thumb{background:#3A3F52;border-radius:4px}
              ::-webkit-scrollbar-thumb:hover{background:#4A5068}

                     font-family:'Segoe UI', system-ui, sans-serif; font-size:17px; line-height:1.55; }
              #mes_text { padding:14px 18px; max-width:980px; word-wrap:break-word; }
              #mes_text a { color:#7DA7F9; }
              #mes_text code { background:#141517; padding:2px 5px; border-radius:4px;
                               font-family:Consolas, monospace; font-size:0.92em; }
              #mes_text pre { background:#141517; padding:10px 12px; border-radius:6px; overflow:auto; }
              #mes_text pre code { background:transparent; padding:0; }
              #mes_text table { border-collapse:collapse; margin:6px 0; }
              #mes_text th, #mes_text td { border:1px solid #55585E; padding:4px 10px; }
              #mes_text blockquote { border-left:3px solid #55585E; margin:6px 0; padding:2px 12px; color:#A9ACB1; }
              #mes_text img { max-width:100%; border-radius:6px; }
              /* Match SillyTavern style.css: quotes get a color only (never italic),
                 and the browser's automatic <q> quotes are suppressed so the
                 literal quotes from the text show exactly once (.mes q:before/after). */
              #mes_text q { color:#E18A1F; }
              #mes_text q i, #mes_text q em { color:inherit; }
              #mes_text q:before, #mes_text q:after { content:''; }
              #mes_text h1, #mes_text h2, #mes_text h3 { border-bottom:1px solid #3C3F44; padding-bottom:4px; }
              #mes_text del { color:#8A8D91; }
            </style>
            </head>
            <body>
            <div id="mes_text"></div>
            <script>
            {{ShowdownJs}}
            </script>
            <script>
            {{PurifyJs}}
            </script>
            <script>
            (function () {
              var text = {{jsText}};
              // Mirror SillyTavern's pre-conversion: quotes inside HTML tags
              // are shielded with \ufffe so the quote regex below can't match
              // them (script.js, the encode_tags guard), then restored.
              text = text.replace(/<([^>]+)>/g, function (_, contents) {
                return '<' + contents.replace(/"/g, '\ufffe') + '>';
              });
              // Quoted text becomes <q>, code/style spans are protected from
              // the quote regex (script.js).
              text = text.replace(
                /<style>[\s\S]*?<\/style>|```[\s\S]*?```|~~~[\s\S]*?~~~|``[\s\S]*?``|`[^`]*`|(".*?")|(\u201C.*?\u201D)|(\u00AB.*?\u00BB)|(\u300C.*?\u300D)|(\u300E.*?\u300F)|(\uFF02.*?\uFF02)/gim,
                function (match, p1, p2, p3, p4, p5, p6) {
                  if (p1) return '<q>"' + p1.slice(1, -1) + '"</q>';
                  if (p2) return '<q>\u201C' + p2.slice(1, -1) + '\u201D</q>';
                  if (p3) return '<q>\u00AB' + p3.slice(1, -1) + '\u00BB</q>';
                  if (p4) return '<q>\u300C' + p4.slice(1, -1) + '\u300D</q>';
                  if (p5) return '<q>\u300E' + p5.slice(1, -1) + '\u300F</q>';
                  if (p6) return '<q>\uFF02' + p6.slice(1, -1) + '\uFF02</q>';
                  return match;
                });
              text = text.replace(/\ufffe/g, '"');
              // Same patch as ST's addShowdownPatch(): restore hashed HTML
              // spans unrestrictedly so raw <img>/<div>/... pass through.
              showdown.subParser('unhashHTMLSpans', function (text, options, globals) {
                'use strict';
                text = globals.converter._dispatch('unhashHTMLSpans.before', text, globals);
                for (var i = 0; i < globals.gHtmlSpans.length; ++i) {
                  var repText = globals.gHtmlSpans[i];
                  var limit = 0;
                  while (/\u00A8C(\d+)C/.test(repText)) {
                    var num = RegExp.$1;
                    repText = repText.replace('\u00A8C' + num + 'C', globals.gHtmlSpans[num]);
                    if (limit > 10000) break;
                    limit++;
                  }
                  text = text.replace('\u00A8C' + i + 'C', repText);
                }
                text = globals.converter._dispatch('unhashHTMLSpans.after', text, globals);
                return text;
              });
              // ST's showdown-underscore extension (public/scripts/showdown-underscore.js):
              // single-underscore words become <em>, outside <code>/<style> spans.
              var underscoreExt = [{
                type: 'output',
                regex: /(<code(?:\s+[^>]*)?>[\s\S]*?<\/code>|<style(?:\s+[^>]*)?>[\s\S]*?<\/style>)|\b(?<!_)_(?!_)(.*?)(?<!_)_(?!_)\b/gi,

                replace: function (match, tagContent, italicContent) {
                  if (tagContent) return match;
                  if (italicContent) return '<em>' + italicContent + '</em>';
                  return match;
                },
              }];
              // Same options as SillyTavern reloadMarkdownProcessor().
              var converter = new showdown.Converter({
                emoji: true,
                literalMidWordUnderscores: true,
                parseImgDimensions: true,
                tables: true,
                underline: true,
                simpleLineBreaks: true,
                strikethrough: true,
                disableForced4SpacesIndentedSublists: true,
                extensions: underscoreExt
              });
              var html = converter.makeHtml(text);
              html = html.replace(/<code(.*)>[\s\S]*?<\/code>/g, function (m) {
                return m.replace(/&amp;/g, '&');
              });
              // Same final step as ST: DOMPurify sanitization (keeps img/video/
              // audio/controls, drops scripts and event handlers), then links
              // open in a new tab like ST's afterSanitizeAttributes hook.
              DOMPurify.addHook('afterSanitizeAttributes', function (node) {
                if ('target' in node) {
                  node.setAttribute('target', '_blank');
                  node.setAttribute('rel', 'noopener');
                }
              });
              html = DOMPurify.sanitize(html);
              document.getElementById('mes_text').innerHTML = html.trim();
            })();
            </script>
            </body>
            </html>
            """;
    }
}