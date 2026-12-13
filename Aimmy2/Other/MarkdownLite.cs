using System.Text;
using System.Text.RegularExpressions;

namespace Whales2.Other
{
    internal enum MdBlockKind { Heading, Paragraph, Bullet, Numbered, TableRow, Code, Rule }

    /// <summary>A piece of text with its formatting. <see cref="Url"/> is set inside a link.</summary>
    internal sealed record MdRun(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Url = null);

    /// <param name="Level">Heading level (1-6), or how deep a list item is nested (0 = top level).</param>
    /// <param name="Marker">A numbered item's number, e.g. "2.".</param>
    /// <param name="Header">A table's header row. Table rows keep their cells apart with <see cref="MarkdownLite.CellSeparator"/> runs.</param>
    internal sealed record MdBlock(MdBlockKind Kind, IReadOnlyList<MdRun> Runs, int Level = 0, string? Marker = null, bool Header = false);

    /// <summary>
    /// The part of Markdown that release notes use: # headings, paragraphs, "- " and "1. " lists (nested by indent),
    /// **bold**, *italic*, `code`, [links](url), ``` code blocks, --- rules, and tables, which become plain lines
    /// with their cells side by side. Anything else is shown as the text it is.
    /// </summary>
    internal static class MarkdownLite
    {
        public const string CellSeparator = "  ·  ";

        private static readonly Regex Heading = new(@"^(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex Rule = new(@"^([-*_])(\s*\1){2,}\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex Bullet = new(@"^(\s*)[-*+]\s+(.*)$", RegexOptions.CultureInvariant);
        private static readonly Regex Numbered = new(@"^(\s*)(\d{1,3})[.)]\s+(.*)$", RegexOptions.CultureInvariant);
        private static readonly Regex TableSeparator = new(@"^\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$", RegexOptions.CultureInvariant);

        private sealed class Pending
        {
            public MdBlockKind Kind;
            public int Level;
            public string? Marker;
            public bool Header;
            public readonly StringBuilder Text = new();
            public List<string>? Cells;
        }

        public static List<MdBlock> Parse(string? markdown)
        {
            var pending = new List<Pending>();
            if (string.IsNullOrEmpty(markdown)) return new List<MdBlock>();

            Pending? paragraph = null, item = null;
            List<string>? code = null;

            foreach (string raw in markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = raw.Replace("\t", "    ");
                string trimmed = line.Trim();

                if (code != null)
                {
                    if (trimmed.StartsWith("```", StringComparison.Ordinal))
                    {
                        pending.Add(CodeBlock(code));
                        code = null;
                    }
                    else code.Add(line.TrimEnd());
                    continue;
                }
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    paragraph = item = null;
                    code = new List<string>();
                    continue;
                }
                if (trimmed.Length == 0)
                {
                    paragraph = item = null;
                    continue;
                }

                Match m;
                if ((m = Heading.Match(trimmed)).Success)
                {
                    paragraph = item = null;
                    var heading = new Pending { Kind = MdBlockKind.Heading, Level = m.Groups[1].Length };
                    heading.Text.Append(m.Groups[2].Value);
                    pending.Add(heading);
                    continue;
                }
                if (Rule.IsMatch(trimmed))
                {
                    paragraph = item = null;
                    pending.Add(new Pending { Kind = MdBlockKind.Rule });
                    continue;
                }
                if (trimmed.StartsWith('|'))
                {
                    paragraph = item = null;
                    if (TableSeparator.IsMatch(trimmed))
                    {
                        // The row above is the header
                        if (pending.Count > 0 && pending[^1].Kind == MdBlockKind.TableRow) pending[^1].Header = true;
                        continue;
                    }
                    pending.Add(new Pending { Kind = MdBlockKind.TableRow, Cells = SplitRow(trimmed) });
                    continue;
                }
                if ((m = Bullet.Match(line)).Success)
                {
                    paragraph = null;
                    item = new Pending { Kind = MdBlockKind.Bullet, Level = IndentLevel(m.Groups[1].Length) };
                    item.Text.Append(m.Groups[2].Value.Trim());
                    pending.Add(item);
                    continue;
                }
                if ((m = Numbered.Match(line)).Success)
                {
                    paragraph = null;
                    item = new Pending { Kind = MdBlockKind.Numbered, Level = IndentLevel(m.Groups[1].Length), Marker = m.Groups[2].Value + "." };
                    item.Text.Append(m.Groups[3].Value.Trim());
                    pending.Add(item);
                    continue;
                }

                if (trimmed.StartsWith('>')) trimmed = trimmed[1..].TrimStart();
                // An indented line right under a list item carries that item on
                var target = item != null && line.Length > 0 && char.IsWhiteSpace(line[0]) ? item : paragraph;
                if (target == null)
                {
                    paragraph = target = new Pending { Kind = MdBlockKind.Paragraph };
                    item = null;
                    pending.Add(paragraph);
                }
                else target.Text.Append(' ');
                target.Text.Append(trimmed);
            }
            if (code != null) pending.Add(CodeBlock(code));

            return pending.Select(p => new MdBlock(p.Kind, Runs(p), p.Level, p.Marker, p.Header)).ToList();
        }

        private static Pending CodeBlock(List<string> lines)
        {
            var block = new Pending { Kind = MdBlockKind.Code };
            block.Text.Append(string.Join("\n", lines));
            return block;
        }

        private static int IndentLevel(int spaces) => Math.Clamp(spaces / 2, 0, 4);

        private static List<string> SplitRow(string row)
        {
            string inner = row.Trim();
            if (inner.StartsWith('|')) inner = inner[1..];
            if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal)) inner = inner[..^1];
            // A "|" inside `code` or escaped as \| belongs to the cell
            var cells = new List<string>();
            var cell = new StringBuilder();
            bool inCode = false;
            for (int i = 0; i < inner.Length; i++)
            {
                char c = inner[i];
                if (c == '\\' && i + 1 < inner.Length && inner[i + 1] == '|') { cell.Append('|'); i++; continue; }
                if (c == '`') inCode = !inCode;
                if (c == '|' && !inCode) { cells.Add(cell.ToString().Trim()); cell.Clear(); continue; }
                cell.Append(c);
            }
            cells.Add(cell.ToString().Trim());
            return cells;
        }

        private static IReadOnlyList<MdRun> Runs(Pending p)
        {
            switch (p.Kind)
            {
                case MdBlockKind.Rule:
                    return Array.Empty<MdRun>();
                case MdBlockKind.Code:
                    return new[] { new MdRun(p.Text.ToString(), Code: true) };
                case MdBlockKind.TableRow:
                    var runs = new List<MdRun>();
                    foreach (var cell in (p.Cells ?? new List<string>()).Where(c => c.Length > 0))
                    {
                        if (runs.Count > 0) runs.Add(new MdRun(CellSeparator));
                        runs.AddRange(ParseInline(cell));
                    }
                    return runs;
                default:
                    return ParseInline(p.Text.ToString());
            }
        }

        public static List<MdRun> ParseInline(string text)
        {
            var runs = new List<MdRun>();
            ParseInline(text, bold: false, italic: false, url: null, runs);
            return Merge(runs);
        }

        private static void ParseInline(string s, bool bold, bool italic, string? url, List<MdRun> runs)
        {
            var buffer = new StringBuilder();
            void Flush()
            {
                if (buffer.Length == 0) return;
                runs.Add(new MdRun(buffer.ToString(), bold, italic, false, url));
                buffer.Clear();
            }

            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];

                if (c == '\\' && i + 1 < s.Length && (char.IsPunctuation(s[i + 1]) || char.IsSymbol(s[i + 1])))
                {
                    buffer.Append(s[i + 1]);
                    i += 2;
                    continue;
                }

                if (c == '`')
                {
                    int ticks = 0;
                    while (i + ticks < s.Length && s[i + ticks] == '`') ticks++;
                    int close = s.IndexOf(new string('`', ticks), i + ticks, StringComparison.Ordinal);
                    if (close > i)
                    {
                        Flush();
                        string code = s[(i + ticks)..close];
                        if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ') code = code[1..^1];
                        runs.Add(new MdRun(code, bold, italic, true, url));
                        i = close + ticks;
                        continue;
                    }
                    buffer.Append('`', ticks);
                    i += ticks;
                    continue;
                }

                if ((c == '*' || c == '_') && i + 1 < s.Length && s[i + 1] == c)
                {
                    string marker = new(c, 2);
                    int close = IndexOutsideCode(s, marker, i + 2);
                    if (close > i + 2)
                    {
                        Flush();
                        ParseInline(s[(i + 2)..close], true, italic, url, runs);
                        i = close + 2;
                        continue;
                    }
                }

                if (c == '*' && i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1]) && s[i + 1] != '*')
                {
                    int close = IndexOutsideCode(s, "*", i + 1);
                    if (close > i + 1 && !char.IsWhiteSpace(s[close - 1]) && (close + 1 >= s.Length || s[close + 1] != '*'))
                    {
                        Flush();
                        ParseInline(s[(i + 1)..close], bold, true, url, runs);
                        i = close + 1;
                        continue;
                    }
                }

                if (c == '[' && url == null)
                {
                    int textEnd = LinkTextEnd(s, i);
                    if (textEnd > i && textEnd + 1 < s.Length && s[textEnd + 1] == '(')
                    {
                        int targetEnd = s.IndexOf(')', textEnd + 2);
                        if (targetEnd > textEnd + 1)
                        {
                            string target = s[(textEnd + 2)..targetEnd].Trim();
                            // [text](url "title"): the title isn't shown
                            int space = target.IndexOf(' ');
                            if (space > 0) target = target[..space];
                            target = target.Trim('<', '>');
                            bool image = i > 0 && s[i - 1] == '!' && buffer.Length > 0 && buffer[^1] == '!';
                            if (image) buffer.Length--;
                            Flush();
                            string inner = s[(i + 1)..textEnd];
                            if (inner.Length == 0) inner = target;
                            ParseInline(inner, bold, italic, target, runs);
                            i = targetEnd + 1;
                            continue;
                        }
                    }
                }

                buffer.Append(c);
                i++;
            }
            Flush();
        }

        /// <summary>The "]" that closes the link text opened at <paramref name="open"/>, skipping `code`; -1 when there is none.</summary>
        private static int LinkTextEnd(string s, int open)
        {
            int depth = 0;
            bool inCode = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '`') inCode = !inCode;
                if (inCode) continue;
                if (c == '[') depth++;
                else if (c == ']' && --depth == 0) return i;
            }
            return -1;
        }

        private static int IndexOutsideCode(string s, string marker, int start)
        {
            bool inCode = false;
            for (int i = start; i <= s.Length - marker.Length; i++)
            {
                if (s[i] == '`') inCode = !inCode;
                if (!inCode && string.CompareOrdinal(s, i, marker, 0, marker.Length) == 0) return i;
            }
            return -1;
        }

        private static List<MdRun> Merge(List<MdRun> runs)
        {
            var merged = new List<MdRun>();
            foreach (var run in runs)
            {
                if (run.Text.Length == 0) continue;
                if (merged.Count > 0 && merged[^1] is var last && !last.Code && !run.Code &&
                    last.Bold == run.Bold && last.Italic == run.Italic && last.Url == run.Url)
                    merged[^1] = last with { Text = last.Text + run.Text };
                else merged.Add(run);
            }
            return merged;
        }

        public static string PlainText(IEnumerable<MdRun> runs) => string.Concat(runs.Select(r => r.Text));

        /// <summary>Only https links to github.com (or its subdomains) are opened from release notes.</summary>
        public static bool IsAllowedLink(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);
        }
    }
}
