using System.Text;
using System.Text.RegularExpressions;

namespace DiskVibe;

// A small CommonMark-style subset for AI responses: headings, paragraphs, lists, quotes, code, rules and pipe tables.
// It produces plain data only; links, images and HTML never become live content.
internal abstract record MdBlock;
internal sealed record MdHeading(int Level, IReadOnlyList<MdInline> Inlines) : MdBlock;
internal sealed record MdParagraph(IReadOnlyList<MdInline> Inlines) : MdBlock;
internal sealed record MdList(bool Ordered, int Start, IReadOnlyList<IReadOnlyList<MdBlock>> Items) : MdBlock;
internal sealed record MdCode(string Text) : MdBlock;
internal sealed record MdQuote(IReadOnlyList<MdBlock> Blocks) : MdBlock;
internal sealed record MdRule : MdBlock;
internal sealed record MdRawText(string Text) : MdBlock;
internal sealed record MdTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock;

internal abstract record MdInline;
internal sealed record MdText(string Text) : MdInline;
internal sealed record MdCodeSpan(string Text) : MdInline;
internal sealed record MdBreak(bool Hard) : MdInline;
internal sealed record MdEmphasis(bool Strong, IReadOnlyList<MdInline> Children) : MdInline;
internal sealed record MdLabel(IReadOnlyList<MdInline> Children) : MdInline;

internal static partial class MarkdownParser
{
    // Deeper quotes, lists or link labels are shown as plain text rather than recursing further.
    internal const int MaxDepth = 32;

    public static IReadOnlyList<MdBlock> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(ExpandTabs).ToList();
        return ParseBlocks(lines, 0);
    }

    private static string ExpandTabs(string line)
    {
        if (!line.Contains('\t')) return line;
        var result = new StringBuilder(line.Length + 8);
        foreach (char c in line)
        {
            if (c == '\t') result.Append(' ', 4 - result.Length % 4);
            else result.Append(c);
        }
        return result.ToString();
    }

    private static List<MdBlock> ParseBlocks(List<string> lines, int depth)
    {
        var blocks = new List<MdBlock>();
        if (depth > MaxDepth)
        {
            string text = string.Join("\n", lines).Trim();
            if (text.Length > 0) blocks.Add(new MdRawText(text));
            return blocks;
        }
        int i = 0;
        while (i < lines.Count)
        {
            string line = lines[i];
            if (IsBlank(line)) { i++; continue; }
            int indent = Indent(line);
            if (indent >= 4)
            {
                var code = new List<string>();
                while (i < lines.Count && (IsBlank(lines[i]) || Indent(lines[i]) >= 4))
                {
                    code.Add(IsBlank(lines[i]) ? "" : lines[i][4..]);
                    i++;
                }
                while (code.Count > 0 && code[^1].Length == 0) code.RemoveAt(code.Count - 1);
                blocks.Add(new MdCode(string.Join("\n", code)));
                continue;
            }
            string body = line[indent..];
            if (Fence().Match(body) is { Success: true } fence)
            {
                string fenceMarker = fence.Groups[1].Value;
                var code = new List<string>();
                i++;
                while (i < lines.Count)
                {
                    string candidate = lines[i];
                    string trimmed = candidate.TrimStart(' ');
                    if (candidate.Length - trimmed.Length < 4 && trimmed.StartsWith(fenceMarker, StringComparison.Ordinal)
                        && trimmed.TrimEnd().All(c => c == fenceMarker[0])) { i++; break; }
                    code.Add(StripIndent(candidate, indent));
                    i++;
                }
                blocks.Add(new MdCode(string.Join("\n", code)));
                continue;
            }
            if (AtxHeading().Match(body) is { Success: true } heading)
            {
                string content = ClosingHashes().Replace(heading.Groups[2].Value.Trim(), "");
                blocks.Add(new MdHeading(heading.Groups[1].Length, ParseInlines(content.Trim(), 0)));
                i++;
                continue;
            }
            if (IsThematicBreak(body)) { blocks.Add(new MdRule()); i++; continue; }
            if (body.StartsWith('>'))
            {
                var quoted = new List<string>();
                while (i < lines.Count && !IsBlank(lines[i]))
                {
                    string current = lines[i];
                    string trimmed = current.TrimStart(' ');
                    if (current.Length - trimmed.Length < 4 && trimmed.StartsWith('>'))
                        quoted.Add(trimmed.Length > 1 && trimmed[1] == ' ' ? trimmed[2..] : trimmed[1..]);
                    else if (quoted.Count > 0 && !StartsBlock(current, interruptsParagraph: true))
                        quoted.Add(current);
                    else break;
                    i++;
                }
                blocks.Add(new MdQuote(ParseBlocks(quoted, depth + 1)));
                continue;
            }
            if (ListMarker(line) is { } marker)
            {
                i = ParseList(lines, i, marker, depth, blocks);
                continue;
            }
            if (IsTableStart(lines, i))
            {
                i = ParseTable(lines, i, blocks);
                continue;
            }
            if (IsHtmlStart(body))
            {
                var raw = new List<string>();
                while (i < lines.Count && !IsBlank(lines[i])) raw.Add(lines[i++]);
                blocks.Add(new MdRawText(string.Join("\n", raw)));
                continue;
            }

            var paragraph = new List<string> { body };
            i++;
            int level = 0;
            while (i < lines.Count && !IsBlank(lines[i]))
            {
                if (SetextUnderline().Match(lines[i]) is { Success: true } underline)
                {
                    level = underline.Groups[1].Value[0] == '=' ? 1 : 2;
                    i++;
                    break;
                }
                if (StartsBlock(lines[i], interruptsParagraph: true) || IsTableStart(lines, i)) break;
                paragraph.Add(lines[i].TrimStart(' '));
                i++;
            }
            var inlines = ParseInlines(string.Join("\n", paragraph).TrimEnd(), 0);
            blocks.Add(level > 0 ? new MdHeading(level, inlines) : new MdParagraph(inlines));
        }
        return blocks;
    }

    private sealed record Marker(bool Ordered, char Delimiter, int Number, int Indent, int ContentIndent, bool Empty);

    private static Marker? ListMarker(string line)
    {
        int indent = Indent(line);
        if (indent >= 4) return null;
        var match = ListItemPattern().Match(line, indent);
        if (!match.Success || match.Index != indent) return null;
        string symbol = match.Groups[1].Value;
        bool ordered = char.IsAsciiDigit(symbol[0]);
        if (!ordered && IsThematicBreak(line[indent..])) return null;
        int spaces = match.Groups[2].Length;
        bool empty = match.Index + match.Length >= line.Length || IsBlank(line[(match.Index + match.Length)..]);
        // One space follows the marker when the item is empty or starts with indented code.
        if (empty || spaces > 4) spaces = Math.Min(spaces, 1);
        return new Marker(ordered, symbol[^1], ordered ? int.Parse(symbol[..^1]) : 0, indent,
            indent + symbol.Length + Math.Max(spaces, 1), empty);
    }

    private static int ParseList(List<string> lines, int i, Marker first, int depth, List<MdBlock> blocks)
    {
        var items = new List<IReadOnlyList<MdBlock>>();
        var marker = first;
        while (true)
        {
            var item = new List<string> { lines[i].Length > marker.ContentIndent ? lines[i][marker.ContentIndent..] : "" };
            i++;
            bool previousBlank = marker.Empty;
            while (i < lines.Count)
            {
                string line = lines[i];
                if (IsBlank(line))
                {
                    item.Add("");
                    previousBlank = true;
                    i++;
                    continue;
                }
                if (Indent(line) >= marker.ContentIndent)
                {
                    item.Add(line[marker.ContentIndent..]);
                    previousBlank = false;
                    i++;
                    continue;
                }
                // A lazy continuation line extends the item's last paragraph; another list marker never does.
                if (!previousBlank && ListMarker(line) is null && !StartsBlock(line, interruptsParagraph: true) && !IsTableStart(lines, i))
                {
                    item.Add(line.TrimStart(' '));
                    i++;
                    continue;
                }
                break;
            }
            while (item.Count > 0 && IsBlank(item[^1])) item.RemoveAt(item.Count - 1);
            items.Add(ParseBlocks(item, depth + 1));
            if (i >= lines.Count || ListMarker(lines[i]) is not { } next
                || next.Ordered != first.Ordered || next.Delimiter != first.Delimiter) break;
            marker = next;
        }
        blocks.Add(new MdList(first.Ordered, first.Number, items));
        return i;
    }

    private static bool IsTableStart(List<string> lines, int i) =>
        i + 1 < lines.Count && Indent(lines[i]) < 4 && lines[i].Contains('|') && TableDelimiter().IsMatch(lines[i + 1])
        && (lines[i + 1].Contains('|') || SplitRow(lines[i]).Count == 1);

    private static int ParseTable(List<string> lines, int i, List<MdBlock> blocks)
    {
        var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>> { SplitRow(lines[i]).Select(cell => ParseInlines(cell, 0)).ToList() };
        i += 2;
        while (i < lines.Count && !IsBlank(lines[i]) && lines[i].Contains('|') && !StartsBlock(lines[i], interruptsParagraph: true))
            rows.Add(SplitRow(lines[i++]).Select(cell => ParseInlines(cell, 0)).ToList());
        blocks.Add(new MdTable(rows));
        return i;
    }

    private static List<string> SplitRow(string line)
    {
        string row = line.Trim();
        if (row.StartsWith('|')) row = row[1..];
        if (row.EndsWith('|') && !row.EndsWith("\\|", StringComparison.Ordinal)) row = row[..^1];
        var cells = new List<string>();
        var cell = new StringBuilder();
        int ticks = 0;
        for (int i = 0; i < row.Length; i++)
        {
            char c = row[i];
            if (c == '\\' && i + 1 < row.Length && row[i + 1] == '|') { cell.Append('|'); i++; continue; }
            if (c == '`') ticks ^= 1;
            if (c == '|' && ticks == 0) { cells.Add(cell.ToString().Trim()); cell.Clear(); continue; }
            cell.Append(c);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    private static bool StartsBlock(string line, bool interruptsParagraph)
    {
        int indent = Indent(line);
        if (indent >= 4) return false;
        string body = line[indent..];
        if (Fence().IsMatch(body) || AtxHeading().IsMatch(body) || IsThematicBreak(body) || body.StartsWith('>') || IsHtmlStart(body))
            return true;
        if (ListMarker(line) is not { } marker) return false;
        // Only "1." or a non-empty bullet may interrupt a paragraph, so prose like "2019. was" stays text.
        return !interruptsParagraph || (!marker.Empty && (!marker.Ordered || marker.Number == 1));
    }

    private static bool IsThematicBreak(string body)
    {
        string compact = body.Replace(" ", "").TrimEnd();
        return compact.Length >= 3 && compact[0] is '*' or '-' or '_' && compact.All(c => c == compact[0]);
    }

    private static bool IsHtmlStart(string body) => HtmlStart().IsMatch(body);
    private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);
    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;
    private static string StripIndent(string line, int count) => line[Math.Min(count, Indent(line))..];

    [GeneratedRegex(@"^(`{3,}|~{3,})")]
    private static partial Regex Fence();
    [GeneratedRegex(@"^(#{1,6})(?:[ \t]+(.*))?$")]
    private static partial Regex AtxHeading();
    [GeneratedRegex(@"(?:^|[ \t]+)#+[ \t]*$")]
    private static partial Regex ClosingHashes();
    [GeneratedRegex(@"^ {0,3}(=+|-+)[ \t]*$")]
    private static partial Regex SetextUnderline();
    [GeneratedRegex(@"\G([-+*]|\d{1,9}[.)])( *)(?=\s|$)")]
    private static partial Regex ListItemPattern();
    [GeneratedRegex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$")]
    private static partial Regex TableDelimiter();
    [GeneratedRegex(@"^<(?:[A-Za-z][A-Za-z0-9-]*[\s/>]|[A-Za-z][A-Za-z0-9-]*$|/[A-Za-z]|!--|\?|![A-Z])")]
    private static partial Regex HtmlStart();
    [GeneratedRegex(@"^<(?:[A-Za-z][A-Za-z0-9+.-]{1,31}:[^\s<>]*|[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*)>")]
    private static partial Regex Autolink();

    private sealed record Delimiter(char Symbol, int Original, bool CanOpen, bool CanClose) : MdInline
    {
        public int Count { get; set; } = Original;
    }

    internal static IReadOnlyList<MdInline> ParseInlines(string text, int depth)
    {
        if (depth > MaxDepth) return [new MdText(text)];
        var nodes = new List<MdInline>();
        var literal = new StringBuilder();
        void Flush()
        {
            if (literal.Length > 0) nodes.Add(new MdText(literal.ToString()));
            literal.Clear();
        }

        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next == '\n') { TrimTrailingSpaces(literal); Flush(); nodes.Add(new MdBreak(true)); i += 2; continue; }
                if (char.IsAsciiLetterOrDigit(next) || next <= ' ' || next > '~') { literal.Append(c); i++; continue; }
                literal.Append(next);
                i += 2;
                continue;
            }
            if (c == '\n')
            {
                bool hard = literal.Length >= 2 && literal[^1] == ' ' && literal[^2] == ' ';
                TrimTrailingSpaces(literal);
                Flush();
                nodes.Add(new MdBreak(hard));
                i++;
                while (i < text.Length && text[i] == ' ') i++;
                continue;
            }
            if (c == '`')
            {
                int run = RunLength(text, i, '`');
                int close = FindBacktickRun(text, i + run, run);
                if (close < 0) { literal.Append('`', run); i += run; continue; }
                string code = text[(i + run)..close].Replace('\n', ' ');
                if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.Any(ch => ch != ' ')) code = code[1..^1];
                Flush();
                nodes.Add(new MdCodeSpan(code));
                i = close + run;
                continue;
            }
            if (c == '[' || (c == '!' && i + 1 < text.Length && text[i + 1] == '['))
            {
                int open = c == '!' ? i + 1 : i;
                if (FindLink(text, open) is { } link)
                {
                    Flush();
                    nodes.Add(new MdLabel(ParseInlines(text[(open + 1)..link.LabelEnd], depth + 1)));
                    i = link.End;
                    continue;
                }
                literal.Append(c);
                i++;
                continue;
            }
            if (c == '<' && Autolink().Match(text[i..Math.Min(text.Length, i + 2048)]) is { Success: true } autolink)
            {
                literal.Append(autolink.Value[1..^1]);
                i += autolink.Length;
                continue;
            }
            if (c is '*' or '_')
            {
                int run = RunLength(text, i, c);
                char before = i == 0 ? '\n' : text[i - 1];
                char after = i + run >= text.Length ? '\n' : text[i + run];
                bool left = !char.IsWhiteSpace(after) && (!IsPunctuation(after) || char.IsWhiteSpace(before) || IsPunctuation(before));
                bool right = !char.IsWhiteSpace(before) && (!IsPunctuation(before) || char.IsWhiteSpace(after) || IsPunctuation(after));
                bool canOpen = c == '*' ? left : left && (!right || IsPunctuation(before));
                bool canClose = c == '*' ? right : right && (!left || IsPunctuation(after));
                Flush();
                nodes.Add(new Delimiter(c, run, canOpen, canClose));
                i += run;
                continue;
            }
            literal.Append(c);
            i++;
        }
        Flush();
        ProcessEmphasis(nodes);
        return Simplify(nodes);
    }

    private static void ProcessEmphasis(List<MdInline> nodes)
    {
        // After a closer finds no opener, later closers of the same kind need not search below it again.
        var floors = new Dictionary<(char, bool, int), int>();
        for (int c = 0; c < nodes.Count;)
        {
            if (nodes[c] is not Delimiter { CanClose: true, Count: > 0 } closer) { c++; continue; }
            var key = (closer.Symbol, closer.CanOpen, closer.Original % 3);
            int floor = floors.GetValueOrDefault(key);
            int opener = -1;
            for (int k = c - 1; k >= floor; k--)
            {
                if (nodes[k] is not Delimiter { CanOpen: true, Count: > 0 } candidate || candidate.Symbol != closer.Symbol) continue;
                bool oddMatch = (candidate.CanClose || closer.CanOpen) && (candidate.Original + closer.Original) % 3 == 0
                    && !(candidate.Original % 3 == 0 && closer.Original % 3 == 0);
                if (!oddMatch) { opener = k; break; }
            }
            if (opener < 0) { floors[key] = c; c++; continue; }
            var start = (Delimiter)nodes[opener];
            int use = start.Count >= 2 && closer.Count >= 2 ? 2 : 1;
            start.Count -= use;
            closer.Count -= use;
            var children = Simplify(nodes.GetRange(opener + 1, c - opener - 1));
            nodes.RemoveRange(opener + 1, c - opener - 1);
            nodes.Insert(opener + 1, new MdEmphasis(use == 2, children));
            foreach (var floorKey in floors.Keys.ToArray())
                if (floors[floorKey] > opener + 1) floors[floorKey] = opener + 1;
            c = opener + 2;
        }
    }

    private static List<MdInline> Simplify(List<MdInline> nodes)
    {
        var result = new List<MdInline>(nodes.Count);
        var text = new StringBuilder();
        foreach (var node in nodes)
        {
            var current = node is Delimiter delimiter ? new MdText(new string(delimiter.Symbol, delimiter.Count)) : node;
            if (current is MdText literal) { text.Append(literal.Text); continue; }
            if (text.Length > 0) { result.Add(new MdText(text.ToString())); text.Clear(); }
            result.Add(current);
        }
        if (text.Length > 0) result.Add(new MdText(text.ToString()));
        return result;
    }

    private readonly record struct LinkSpan(int LabelEnd, int End);

    private static LinkSpan? FindLink(string text, int open)
    {
        // Bounded scans keep long streaming responses with stray brackets linear.
        const int MaxLabel = 1000, MaxDestination = 2048;
        int depth = 0;
        int labelEnd = -1;
        for (int i = open; i < text.Length && i - open <= MaxLabel; i++)
        {
            char c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '`')
            {
                int run = RunLength(text, i, '`');
                int close = FindBacktickRun(text, i + run, run);
                i = close < 0 ? i + run - 1 : close + run - 1;
                continue;
            }
            if (c == '[') depth++;
            else if (c == ']' && --depth == 0) { labelEnd = i; break; }
        }
        if (labelEnd < 0 || labelEnd + 1 >= text.Length || text[labelEnd + 1] != '(') return null;
        int parens = 0;
        for (int i = labelEnd + 1; i < text.Length && i - labelEnd <= MaxDestination; i++)
        {
            char c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '\n' && i + 1 < text.Length && text[i + 1] == '\n') return null;
            if (c == '(') parens++;
            else if (c == ')' && --parens == 0) return new LinkSpan(labelEnd, i + 1);
        }
        return null;
    }

    private static int FindBacktickRun(string text, int from, int length)
    {
        for (int i = from; i < text.Length;)
        {
            if (text[i] != '`') { i++; continue; }
            int run = RunLength(text, i, '`');
            if (run == length) return i;
            i += run;
        }
        return -1;
    }

    private static int RunLength(string text, int i, char c)
    {
        int end = i;
        while (end < text.Length && text[end] == c) end++;
        return end - i;
    }

    private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    private static void TrimTrailingSpaces(StringBuilder builder)
    {
        int length = builder.Length;
        while (length > 0 && builder[length - 1] == ' ') length--;
        builder.Length = length;
    }
}
