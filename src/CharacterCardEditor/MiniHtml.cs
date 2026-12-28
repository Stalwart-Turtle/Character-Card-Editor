using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace CharacterCardEditor;

/// <summary>
/// Minimal, dependency-free HTML fragment renderer for read-only card
/// previews (Creator Notes etc.). Handles the markup character cards
/// actually use: p, div, br, b, strong, i, em, u, h1-h6, ul, ol, li,
/// a, code, pre, span — plus named and numeric character entities.
/// Unknown tags are stripped, their inner text kept. Not a full HTML
/// implementation by design; cards carry simple formatting.
/// </summary>
public static class MiniHtml
{
    private static readonly Dictionary<string, double> HeadingSizes = new()
    {
        ["h1"] = 28, ["h2"] = 23, ["h3"] = 19, ["h4"] = 16, ["h5"] = 13.5, ["h6"] = 12,
    };

    public static FlowDocument ToFlowDocument(string html, double fontSize = 13, Brush? foreground = null)
    {
        foreground ??= Brushes.White;
        var doc = new FlowDocument
        {
            FontSize = fontSize,
            Foreground = foreground,
            PagePadding = new Thickness(12, 10, 12, 10),
            FontFamily = new FontFamily("Segoe UI"),
        };
        var blocks = doc.Blocks;

        List? listTarget = null;     // open <ul>/<ol> receiving <li>s
        ListItem? openItem = null;   // <li> currently open (flat lists only)
        var cur = NewParagraph(new Thickness(0, 0, 0, 8));
        var inline = new Stack<Hyperlink>();
        int bold = 0, italic = 0, underline = 0, mono = 0;
        bool inPre = false;
        bool skip = false; // inside <style>/<script>/<head>/<title>: never rendered

        static Paragraph NewParagraph(Thickness margin) => new() { Margin = margin };

        void AddBlock(Paragraph p)
        {
            if (p.Parent is null) blocks.Add(p);
        }

        /// <summary>Starts a new block; a no-op inside an open &lt;li&gt; (li owns its paragraph).</summary>
        void StartBlock(Thickness? margin = null, double size = 0, bool boldHead = false)
        {
            if (openItem is not null) return;
            if (cur.Inlines.Count > 0) AddBlock(cur);
            cur = NewParagraph(margin ?? new Thickness(0, 0, 0, 8));
            if (size > 0) cur.FontSize = size;
            if (boldHead) cur.FontWeight = FontWeights.Bold;
        }

        void Sink(Inline run)
        {
            if (inline.Count > 0) inline.Peek().Inlines.Add(run);
            else cur.Inlines.Add(run);
        }

        int i = 0;
        while (i < html.Length)
        {
            if (html[i] == '<')
            {
                int close = html.IndexOf('>', i);
                if (close < 0) break;
                string raw = html[i..(close + 1)];
                i = close + 1;
                HandleTag(raw);
                continue;
            }
            int next = html.IndexOf('<', i);
            if (next < 0) next = html.Length;
            string text = html[i..next];
            i = next;
            if (text.Length == 0) continue;
            if (skip) continue; // raw text of style/script/head is metadata, not content
            if (!inPre) text = CollapseWs(text);
            text = DecodeEntities(text);
            if (text.Length == 0) continue;

            var run = new Run(text);
            if (bold > 0) run.FontWeight = FontWeights.Bold;
            if (italic > 0) run.FontStyle = FontStyles.Italic;
            if (underline > 0) run.TextDecorations = TextDecorations.Underline;
            if (mono > 0 || inPre)
            {
                run.FontFamily = new FontFamily("Consolas");
                run.Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xDC, 0xFE));
            }
            Sink(run);
        }
        Flush();

        void HandleTag(string tag)
        {
            if (tag.StartsWith("<!") || tag.StartsWith("<?")) return; // comment / decl
            string body = tag[1..^1].Trim();
            bool isClose = body.StartsWith('/');
            if (isClose) body = body[1..].Trim();
            if (body.EndsWith('/')) body = body[..^1].Trim();
            var nameChars = new StringBuilder();
            foreach (char c in body)
            {
                if (char.IsLetterOrDigit(c)) nameChars.Append(c);
                else break;
            }
            string name = nameChars.ToString().ToLowerInvariant();

            switch (name)
            {
                case "br":
                    (inline.Count > 0 ? inline.Peek().Inlines : (InlineCollection)cur.Inlines).Add(new LineBreak());
                    break;

                case "b":
                case "strong":
                    if (isClose) bold = Math.Max(0, bold - 1); else bold++;
                    break;
                case "i":
                case "em":
                    if (isClose) italic = Math.Max(0, italic - 1); else italic++;
                    break;
                case "u":
                case "ins":
                    if (isClose) underline = Math.Max(0, underline - 1); else underline++;
                    break;
                case "code":
                    if (isClose) mono = Math.Max(0, mono - 1); else mono++;
                    break;
                case "span":
                case "font":
                case "small":
                case "big":
                    break; // ignored wrappers

                case "style":
                case "script":
                case "head":
                case "title":
                    if (isClose) skip = false;
                    else skip = true;
                    break;

                case "a":
                    if (isClose) { if (inline.Count > 0) inline.Pop(); }
                    else
                    {
                        var link = new Hyperlink();
                        var href = ExtractAttr(body, "href");
                        if (href is not null && Uri.TryCreate(href, UriKind.RelativeOrAbsolute, out var uri))
                            link.NavigateUri = uri;
                        inline.Push(link);
                    }
                    break;

                case "p":
                case "div":
                case "blockquote":
                    StartBlock();
                    break;

                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                    StartBlock(new Thickness(0, 8, 0, 6), HeadingSizes[name], boldHead: true);
                    break;

                case "pre":
                    if (isClose) { inPre = false; StartBlock(); }
                    else { StartBlock(); inPre = true; }
                    break;

                case "ul":
                case "ol":
                    if (isClose) { listTarget = null; openItem = null; }
                    else
                    {
                        var list = new List { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(20, 0, 0, 0) };
                        if (name == "ol") list.MarkerStyle = TextMarkerStyle.Decimal;
                        blocks.Add(list);
                        listTarget = list;
                        openItem = null;
                    }
                    break;

                case "li":
                    if (isClose) { openItem = null; }
                    else
                    {
                        listTarget ??= EnsureList();
                        var li = new ListItem { Margin = new Thickness(0, 0, 0, 4) };
                        cur = NewParagraph(new Thickness(0, 0, 0, 2));
                        li.Blocks.Add(cur);
                        listTarget.ListItems.Add(li);
                        openItem = li;
                    }
                    break;

                default:
                    break; // unknown tag: strip, keep inner text
            }
        }

        List EnsureList()
        {
            var list = new List { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(20, 0, 0, 0) };
            blocks.Add(list);
            return list;
        }

        void Flush()
        {
            if (cur.Inlines.Count > 0) AddBlock(cur);
        }

        return doc;
    }

    private static string CollapseWs(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool pending = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) { pending = true; continue; }
            if (pending && sb.Length > 0) sb.Append(' ');
            pending = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string DecodeEntities(string s)
    {
        if (!s.Contains('&')) return s;
        var sb = new StringBuilder(s.Length);
        for (int k = 0; k < s.Length; k++)
        {
            if (s[k] != '&') { sb.Append(s[k]); continue; }
            int semi = s.IndexOf(';', k + 1);
            if (semi < 0 || semi - k > 11) { sb.Append(s[k]); continue; }
            string ent = s[(k + 1)..semi];
            char? ch = ent switch
            {
                "amp" => '&', "lt" => '<', "gt" => '>', "quot" => '"',
                "apos" => '\'', "nbsp" => ' ', "hellip" => '…',
                "mdash" => '—', "ndash" => '–', "lsquo" => '‘', "rsquo" => '’',
                "ldquo" => '“', "rdquo" => '”', "copy" => '©', "trade" => '™',
                _ => null,
            };
            if (ch is null && ent.Length > 1 && ent[0] == '#')
            {
                bool ok = true;
                long code = 0;
                if (ent.Length > 2 && (ent[1] == 'x' || ent[1] == 'X'))
                {
                    foreach (char c in ent[2..])
                    {
                        if (!Uri.IsHexDigit(c)) { ok = false; break; }
                        code = code * 16 + Convert.ToInt32(c.ToString(), 16);
                    }
                }
                else
                {
                    foreach (char c in ent[1..])
                    {
                        if (!char.IsDigit(c)) { ok = false; break; }
                        code = code * 10 + (c - '0');
                    }
                }
                if (ok && code is > 0 and <= 0x10FFFF) ch = (char)code;
            }
            if (ch is not null) { sb.Append(ch.Value); k = semi; }
            else sb.Append(s[k]);
        }
        return sb.ToString();
    }

    private static string? ExtractAttr(string body, string attr)
    {
        int idx = body.IndexOf(attr, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int eq = body.IndexOf('=', idx + attr.Length);
        if (eq < 0) return null;
        int p = eq + 1;
        while (p < body.Length && char.IsWhiteSpace(body[p])) p++;
        if (p >= body.Length) return null;
        if (body[p] is '"' or '\'')
        {
            char q = body[p];
            int end = body.IndexOf(q, p + 1);
            return end < 0 ? null : body[(p + 1)..end];
        }
        int sp = body.IndexOfAny([' ', '\t'], p);
        return sp < 0 ? body[p..] : body[p..sp];
    }
}