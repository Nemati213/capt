using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Capt.Core;

/// <summary>
/// The answer as it is shown: ordinary text instead of Markdown and LaTeX. Copying, files and later requests
/// use the original. Code stays as it is, and so does everything that may be something other than markup.
/// </summary>
public static partial class PlainAnswer
{
    // Finished pieces such as code and formulas wait in a list, so the rules for Markdown do not touch them.
    private const char Opening = '\uE000', Closing = '\uE001', LineBreak = '\uE002';
    private static readonly SearchValues<char> Markup = SearchValues.Create("\\$*_`#>|<[-~");

    /// <param name="growing">
    /// The answer is still being generated. An unfinished formula or marker at its end is held back until the rest arrives.
    /// </param>
    public static string From(string text, bool growing = false)
    {
        if (text.AsSpan().IndexOfAny(Markup) < 0) return text;
        text = text.Replace("\r\n", "\n");
        if (growing) text = UnfinishedMarker().Replace(text, "");

        var output = new StringBuilder(text.Length);
        var part = new StringBuilder();
        string? fence = null;
        var formula = false;
        void EndProse(bool last)
        {
            // Each line adds its own break, so the text always ends with an extra one.
            if (part.Length > 0) output.Append(Prose(part.ToString(0, part.Length - 1), growing && last)).Append('\n');
            part.Clear();
        }
        void EndCode()
        {
            var code = part.ToString();
            output.Append(formula && PlainMath.From(code) is { } plain ? plain + "\n" : code);
            part.Clear();
        }
        foreach (var line in text.Split('\n'))
        {
            if (fence is not null)
            {
                if (IsFenceEnd(line, fence))
                {
                    EndCode();
                    fence = null;
                }
                else part.Append(line).Append('\n');
            }
            else if (FenceStart().Match(line) is { Success: true } start)
            {
                EndProse(last: false);
                fence = start.Groups[1].Value;
                formula = start.Groups[2].Value.Trim() == "math";
            }
            else part.Append(line).Append('\n');
        }
        if (fence is null) EndProse(last: true);
        else EndCode();
        return output.ToString().TrimEnd();
    }

    private static bool IsFenceEnd(string line, string fence)
    {
        var mark = line.AsSpan().Trim();
        return mark.Length >= fence.Length && mark.TrimStart(fence[0]).IsEmpty;
    }

    private static string Prose(string text, bool growing)
    {
        var pieces = new List<string>();
        var marked = new StringBuilder(text.Length);
        Extract(text, growing, marked, pieces);
        var lines = marked.ToString().Split('\n');
        var count = lines.Length;
        // "##" or a part of a table rule does not show yet what it will become.
        if (growing)
            while (count > 0 && UnfinishedLine().IsMatch(lines[count - 1])) count--;

        var result = new List<string>(count);
        var table = false;
        for (var i = 0; i < count; i++)
        {
            var line = lines[i];
            var rule = false;
            if (table) table = line.Contains('|');
            else if (line.Contains('|'))
            {
                table = rule = i + 1 < lines.Length && lines[i + 1].Contains('|') && TableRule().IsMatch(lines[i + 1]);
                // The first row of a table looks like |x| until its rule arrives.
                if (!table && growing && i == count - 1 && line.TrimStart().StartsWith('|')) break;
            }
            line = table ? Cells(line) : WithoutLineMarker(line);
            if (line.Contains('*'))
            {
                line = Bold().Replace(line, "$1");
                line = Italic().Replace(line, "$1");
                if (growing && i == count - 1) line = OpenedEmphasis().Replace(line, "");
            }
            if (line.Contains('_'))
            {
                line = Underlined().Replace(line, "$1");
                // __init__ is a name, __важно__ is a mark.
                line = DoubleUnderlined().Replace(line, match =>
                    match.Groups[1].Value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? match.Value : match.Groups[1].Value);
            }
            result.Add(line.Replace(LineBreak, table ? ' ' : '\n').TrimEnd());
            if (rule) i++;
        }
        return Piece().Replace(string.Join("\n", result), match =>
            pieces[int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture)]);
    }

    private static string WithoutLineMarker(string line)
    {
        if (line.AsSpan().TrimStart() is not ['#' or '>' or '-' or '*' or '_', ..]) return line;
        if (HorizontalRule().IsMatch(line)) return "";
        line = Quote().Replace(line, "");
        if (Heading().Match(line) is { Success: true } heading) return heading.Groups[1].Value;
        return Bullet().Replace(line, match => match.Groups[1].Value + (match.Groups[2].Value.Trim() switch
        {
            "" => "• ",
            "[ ]" => "☐ ",
            _ => "✓ "
        }));
    }

    private static string Cells(string line)
    {
        line = line.Trim();
        if (line.StartsWith('|')) line = line[1..];
        if (line.EndsWith('|')) line = line[..^1];
        return string.Join(" | ", line.Split('|').Select(cell => cell.Trim()));
    }

    /// <summary>Copies the text and replaces code, formulas, links, addresses and escaped characters with numbered marks.</summary>
    private static void Extract(string text, bool growing, StringBuilder result, List<string> pieces)
    {
        void Keep(string piece)
        {
            result.Append(Opening).Append(pieces.Count).Append(Closing);
            pieces.Add(piece);
        }

        var paragraphEnd = -1;
        for (var i = 0; i < text.Length;)
        {
            if (paragraphEnd <= i)
                paragraphEnd = BlankLine().Match(text, i) is { Success: true } blank ? Math.Max(blank.Index, i + 1) : text.Length;
            // Only the end of the text can be waiting for more.
            var pending = growing && paragraphEnd == text.Length;
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if ((next is ':' or '\\' or 't' || c is '\\' or '%') && (i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                Address().Match(text, i) is { Success: true } address)
            {
                Keep(address.Value);
                i += address.Length;
                continue;
            }
            switch (c)
            {
                case '`':
                {
                    var run = 1;
                    while (i + run < text.Length && text[i + run] == '`') run++;
                    var end = FindTicks(text, i + run, paragraphEnd, run);
                    if (end < 0 && !pending)
                    {
                        result.Append('`', run);
                        i += run;
                        continue;
                    }
                    var code = text[(i + run)..(end < 0 ? text.Length : end)].Replace('\n', ' ');
                    if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && !string.IsNullOrWhiteSpace(code)) code = code[1..^1];
                    Keep(code);
                    i = end < 0 ? text.Length : end + run;
                    continue;
                }
                case '\\' when next is '(' or '[':
                case '$' when next == '$':
                {
                    var close = c == '$' ? "$$" : next == '(' ? "\\)" : "\\]";
                    var end = text.IndexOf(close, i + 2, paragraphEnd - Math.Min(paragraphEnd, i + 2), StringComparison.Ordinal);
                    if (end < 0 && pending) return;
                    // Without a closing mark only the opening one is skipped. A broken formula stays whole.
                    end = end < 0 ? i + 2 : end + 2;
                    Keep((end > i + 3 ? PlainMath.From(text[(i + 2)..(end - 2)]) : null) ?? text[i..end]);
                    i = end;
                    continue;
                }
                case '$':
                {
                    var end = FormulaEnd(text, i, out var unfinished);
                    if (unfinished && pending) return;
                    if (end < 0) break;
                    Keep(PlainMath.From(text[(i + 1)..end]) ?? text[i..(end + 1)]);
                    i = end + 1;
                    continue;
                }
                case '\\' when next == '\\':
                    Keep("\\\\");
                    i += 2;
                    continue;
                case '\\' when char.IsAsciiLetter(next) && (i == 0 || !char.IsAsciiLetter(text[i - 1])):
                {
                    var end = PlainMath.Command(text, i, out var plain, out var unfinished);
                    if (unfinished && pending) return;
                    if (end < 0) break;
                    Keep(plain);
                    i = end;
                    continue;
                }
                case '\\' when "*_#`[]()~>-!|$%&{}".Contains(next) || next == '.' && i > 0 && char.IsAsciiDigit(text[i - 1]):
                    Keep(next.ToString());
                    i += 2;
                    continue;
                case '[' or '!' when c == '[' || next == '[':
                {
                    if (Link().Match(text, i) is { Success: true } link)
                    {
                        var (title, url) = (link.Groups[1].Value, link.Groups[2].Value);
                        // The title may have its own markup.
                        if (title != url && title.Length > 0) Extract(title, false, result, pieces);
                        Keep(title == url || title.Length == 0 ? url : $" ({url})");
                        i += link.Length;
                        continue;
                    }
                    if (pending && UnfinishedLink().IsMatch(text, i)) return;
                    break;
                }
                case '<':
                {
                    if (Tag().Match(text, i) is { Success: true } tag)
                    {
                        if (tag.Groups["url"] is { Success: true } url) Keep(url.Value);
                        else if (tag.Groups["script"] is { Success: true } script)
                        {
                            var up = tag.Groups["kind"].Value == "sup";
                            Keep(PlainMath.Script(script.Value, up) ?? (up ? "^" : "_") + script.Value);
                        }
                        else result.Append(LineBreak);
                        i += tag.Length;
                        continue;
                    }
                    if (pending && UnfinishedTag().IsMatch(text, i)) return;
                    break;
                }
                case Opening or Closing or LineBreak:
                    Keep(c.ToString());
                    i++;
                    continue;
            }
            result.Append(c);
            i++;
        }
    }

    /// <summary>The end of code that started with the same number of backticks, or -1.</summary>
    private static int FindTicks(string text, int from, int limit, int run)
    {
        while (from < limit)
        {
            if (text[from] != '`')
            {
                from++;
                continue;
            }
            var start = from;
            while (from < limit && text[from] == '`') from++;
            if (from - start == run) return start;
        }
        return -1;
    }

    /// <summary>
    /// The closing dollar of a formula on the same line, or -1. A dollar is also money and a shell variable:
    /// "$5 и $10" has no formula.
    /// </summary>
    private static int FormulaEnd(string text, int start, out bool unfinished)
    {
        unfinished = false;
        var end = start + 1;
        while (end < text.Length && text[end] is not ('$' or '\n')) end += text[end] == '\\' ? 2 : 1;
        end = Math.Min(end, text.Length);
        var content = text.AsSpan(start + 1, end - start - 1);
        var signs = content.IndexOfAny("\\^_{") >= 0;
        if (start > 0 && char.IsLetterOrDigit(text[start - 1]) && !signs) return -1;
        if (!signs && Words().IsMatch(content)) return -1;
        if (end == text.Length)
        {
            unfinished = true;
            return -1;
        }
        if (text[end] == '\n' || content.IsWhiteSpace()) return -1;
        // Models sometimes write $ \frac{1}{2} $, but "5 $ и 6 $" is money.
        if ((char.IsWhiteSpace(content[0]) || char.IsWhiteSpace(content[^1])) && content.IndexOf('\\') < 0) return -1;
        return end + 1 < text.Length && char.IsAsciiLetterOrDigit(text[end + 1]) ? -1 : end;
    }

    [GeneratedRegex(@"(?:[*_`$~\\]+|\\+[A-Za-z]*)\z")]
    private static partial Regex UnfinishedMarker();
    [GeneratedRegex(@"^\s*[#>\-=|: ]*$")]
    private static partial Regex UnfinishedLine();
    [GeneratedRegex(@"\G!?\[(?:[^\]\n]{0,80}|[^\]\n]*\](?:\([^)\n]*)?)\z")]
    private static partial Regex UnfinishedLink();
    [GeneratedRegex(@"\G<(?:/?[a-z]{0,3}|(sub|sup)>[^<\n]{0,20}(?:</?[a-z]{0,3})?)\z")]
    private static partial Regex UnfinishedTag();
    [GeneratedRegex(@"^\s*(`{3,}|~{3,})([^`]*)$")]
    private static partial Regex FenceStart();
    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLine();
    /// <summary>Web addresses and Windows paths, where "_", "*" and "\" are ordinary characters.</summary>
    [GeneratedRegex(@"\G(?:https?://|[A-Za-z]:\\|\\\\\w|\.{1,2}\\\w|%\w+%\\)(?:[^\s*`""'<>|«»)\]]|\*(?=\w))*")]
    private static partial Regex Address();
    [GeneratedRegex(@"\G!?\[([^\]\n]*)\]\(<?((?:[^()\s<>]|\([^()\s]*\))+)>?(?:\s+""[^""\n]*"")?\)")]
    private static partial Regex Link();
    [GeneratedRegex(@"\G<(?:br\s*/?|(?<kind>sub|sup)>(?<script>[^<>\n]{1,20})</\k<kind>|(?<url>https?://[^\s<>]+))>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"(?<![\\\p{L}])(?:\p{L}{3,}\s+\p{L}{2,}|\p{L}{2,}\s+\p{L}{3,})")]
    private static partial Regex Words();
    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex TableRule();
    [GeneratedRegex(@"^\s{0,3}([-*_])(?:\s*\1){2,}\s*$")]
    private static partial Regex HorizontalRule();
    // "> 5" may be a comparison.
    [GeneratedRegex(@"^\s{0,3}(?:>\s?)+(?!\s*\d)")]
    private static partial Regex Quote();
    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$")]
    private static partial Regex Heading();
    [GeneratedRegex(@"^(\s*)[-*]\s+(\[[ xX]\]\s+)?")]
    private static partial Regex Bullet();
    // 2**3**2 and a*b*c are arithmetic: a mark does not start right after a letter, a digit or a bracket.
    [GeneratedRegex(@"(?<![A-Za-z0-9)\]])\*\*(?=\S)((?:(?!\*\*).)+?)(?<=\S)\*\*")]
    private static partial Regex Bold();
    [GeneratedRegex(@"(?<![\w*)\]])\*(?=[^\s*])([^*]+?)(?<=[^\s*])\*(?![\w*])")]
    private static partial Regex Italic();
    [GeneratedRegex(@"(?<!\w)_(?=[^\s_])([^_]+?)(?<=[^\s_])_(?!\w)")]
    private static partial Regex Underlined();
    [GeneratedRegex(@"(?<!\w)__(?=[^\s_])((?:(?!__).)+?)(?<=[^\s_])__(?!\w)")]
    private static partial Regex DoubleUnderlined();
    [GeneratedRegex(@"(?<![\w*)\]])\*{1,3}(?=[^\s*])")]
    private static partial Regex OpenedEmphasis();
    [GeneratedRegex(@"\uE000(\d+)\uE001")]
    private static partial Regex Piece();
}
