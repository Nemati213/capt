using System.Text;

namespace Capt.Core;

/// <summary>
/// Writes LaTeX as ordinary text: \frac{x^2}{2} becomes x²/2. Adds brackets where the flat form would change
/// the meaning. Unknown commands stay as they are, and a formula with unbalanced braces is refused as a whole.
/// </summary>
internal sealed class PlainMath
{
    // The text comes from a model. Without a limit, thousands of nested braces would overflow the stack.
    private const int MaxDepth = 100;

    private enum Kind
    {
        Number, Letter, Symbol, Function, Large, Root, Fraction, Group, Text,
        /// <summary>A character with the spacing of the source.</summary>
        Operator,
        /// <summary>A command such as \le with a space on both sides.</summary>
        Relation,
        /// <summary>A command such as \cdot with equal spacing on both sides.</summary>
        Binary,
        Open, Close, Comma, Space, Break
    }

    /// <param name="Gap">A letter or a number right after this atom would look like a part of it.</param>
    private readonly record struct Atom(Kind Kind, string Text, bool Gap = false)
    {
        /// <summary>Something that multiplies its neighbour when nothing stands between them.</summary>
        public bool IsFactor => Kind <= Kind.Text;
    }

    private static readonly Dictionary<string, Atom> Symbols = CreateSymbols();
    private static readonly HashSet<string> WithArguments =
    [
        "frac", "dfrac", "tfrac", "cfrac", "sqrt", "binom", "dbinom", "tbinom", "mathbb", "operatorname",
        "text", "textbf", "textit", "textrm", "textsf", "texttt", "textnormal", "mbox", "hbox",
        "mathrm", "mathbf", "mathit", "mathsf", "mathtt", "mathcal", "mathfrak", "mathscr", "boldsymbol", "bm",
        "boxed", "fbox", "underbrace", "overbrace", "underline",
        "vec", "overrightarrow", "hat", "widehat", "bar", "overline", "tilde", "widetilde", "dot", "ddot",
        "pmod", "tag", "label", "hspace", "xrightarrow", "begin"
    ];
    private static readonly HashSet<string> Ignored =
    [
        "left", "right", "middle", "big", "Big", "bigg", "Bigg", "bigl", "bigr", "Bigl", "Bigr", "biggl", "biggr",
        "Biggl", "Biggr", "displaystyle", "textstyle", "scriptstyle", "limits", "nolimits", "nonumber", "notag", "hline"
    ];
    /// <summary>Operators whose lower limit is written in brackets: lim(x→0).</summary>
    private static readonly string[] Limits = ["lim", "max", "min", "sup", "inf", "limsup", "liminf", "argmax", "argmin"];

    private const string Normal = "0123456789+-=()abcdefghijklmnoprstuvwxyzT";
    private const string Raised = "⁰¹²³⁴⁵⁶⁷⁸⁹⁺⁻⁼⁽⁾ᵃᵇᶜᵈᵉᶠᵍʰⁱʲᵏˡᵐⁿᵒᵖʳˢᵗᵘᵛʷˣʸᶻᵀ";
    // There is no low comma, but x₁,₂ is a usual way to write two roots.
    private const string NormalLow = "0123456789+-=()aehijklmnoprstuvx,";
    private const string Lowered = "₀₁₂₃₄₅₆₇₈₉₊₋₌₍₎ₐₑₕᵢⱼₖₗₘₙₒₚᵣₛₜᵤᵥₓ,";

    private readonly string _tex;
    private int _at;
    private int _depth;
    private bool _broken;

    private PlainMath(string tex, int start) => (_tex, _at) = (tex, start);

    /// <summary>The text of a whole formula without its delimiters, or null when its braces do not match.</summary>
    public static string? From(string tex)
    {
        var math = new PlainMath(tex, 0);
        var row = math.Row();
        return math._broken ? null : Tidy(Join(row));
    }

    /// <summary>
    /// Reads one known command with its arguments and scripts outside a formula.
    /// Returns its end, or -1 when nothing known is there. <paramref name="unfinished"/> tells that the text ended first.
    /// </summary>
    public static int Command(string text, int start, out string plain, out bool unfinished)
    {
        plain = "";
        unfinished = false;
        var end = start + 1;
        while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
        var name = text[(start + 1)..end];
        if (WithArguments.Contains(name))
        {
            if (end == text.Length || text[end] != '{' && !(name == "sqrt" && text[end] == '[')) return -1;
        }
        else if (!Symbols.ContainsKey(name)) return -1;
        // \log\file is a path.
        else if (end < text.Length && text[end] is '\\' or '.' or ':' && end + 1 < text.Length &&
                 char.IsAsciiLetter(text[end + 1])) return -1;

        var math = new PlainMath(text, start);
        var row = new List<Atom>();
        math.Next(row);
        while (!math._broken && math._at < text.Length && text[math._at] is '^' or '_') math.Next(row);
        if (math._broken)
        {
            unfinished = math._at >= text.Length && math._depth == 0;
            return -1;
        }
        plain = Tidy(Join(row));
        return math._at;
    }

    /// <summary>Raised or lowered text, or null when Unicode has no such form for one of its characters.</summary>
    public static string? Script(string text, bool up)
    {
        var (from, to) = up ? (Normal, Raised) : (NormalLow, Lowered);
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var index = from.IndexOf(c is '−' ? '-' : c);
            if (index < 0) return null;
            result.Append(to[index]);
        }
        return result.ToString();
    }

    private List<Atom> Row(char close = '\0', bool cells = false)
    {
        var row = new List<Atom>();
        while (_at < _tex.Length && !_broken && (close == '\0' || _tex[_at] != close))
        {
            if (cells && (_tex[_at] == '&' || Follows(@"\\") || Follows(@"\end{"))) break;
            Next(row);
        }
        if (close != '\0' && !_broken)
        {
            if (_at == _tex.Length) _broken = true;
            else _at++;
        }
        return row;
    }

    private void Next(List<Atom> row)
    {
        if (++_depth > MaxDepth)
        {
            _broken = true;
            return;
        }
        Read(row);
        _depth--;
    }

    private void Read(List<Atom> row)
    {
        var c = _tex[_at];
        if (char.IsWhiteSpace(c) || c == '~')
        {
            _at++;
            AddSpace(row);
            return;
        }
        if (char.IsAsciiDigit(c))
        {
            var start = _at++;
            while (_at < _tex.Length && (char.IsAsciiDigit(_tex[_at]) || _tex[_at] is '.' or ',' &&
                   _at + 1 < _tex.Length && char.IsAsciiDigit(_tex[_at + 1]))) _at++;
            row.Add(new(Kind.Number, _tex[start.._at]));
            return;
        }
        switch (c)
        {
            case '\\': ReadCommand(row); return;
            case '{':
                _at++;
                row.Add(Grouped(Row('}')));
                return;
            case '}': _broken = true; return;
            case '^' or '_':
                _at++;
                AddScript(row, c == '^');
                return;
        }
        _at++;
        switch (c)
        {
            case '&': return;
            case '\'': Append(row, "′"); return;
            case '!': Append(row, "!"); return;
            case '(' or '[': row.Add(new(Kind.Open, c.ToString())); return;
            case ')' or ']': row.Add(new(Kind.Close, c.ToString())); return;
            case ',' or ';': row.Add(new(Kind.Comma, c.ToString())); return;
        }
        if (char.IsHighSurrogate(c) && _at < _tex.Length) row.Add(new(Kind.Letter, _tex[(_at - 1)..++_at]));
        else row.Add(new(char.IsLetter(c) ? Kind.Letter : Kind.Operator, c.ToString()));
    }

    private void ReadCommand(List<Atom> row)
    {
        if (++_at == _tex.Length)
        {
            _broken = true;
            return;
        }
        var c = _tex[_at];
        if (!char.IsAsciiLetter(c))
        {
            _at++;
            switch (c)
            {
                case '\\':
                    SkipRowSpacing();
                    row.Add(new(Kind.Break, "\n"));
                    return;
                case '!': return;
                case ',' or ':' or ';' or '>' or ' ' or '\n': AddSpace(row); return;
                case '{': row.Add(new(Kind.Open, "{")); return;
                case '}': row.Add(new(Kind.Close, "}")); return;
                case '|': row.Add(new(Kind.Operator, "‖")); return;
                default: row.Add(new(Kind.Text, c.ToString())); return;
            }
        }
        var start = _at;
        while (_at < _tex.Length && char.IsAsciiLetter(_tex[_at])) _at++;
        var name = _tex[start.._at];
        if (Symbols.TryGetValue(name, out var symbol))
        {
            if (symbol.Kind == Kind.Space) AddSpace(row);
            else row.Add(symbol);
            return;
        }
        if (Ignored.Contains(name))
        {
            SkipSpaces();
            // \left. and \right. stand for a missing bracket.
            if (name is "left" or "right" && _at < _tex.Length && _tex[_at] == '.') _at++;
            return;
        }
        switch (name)
        {
            case "frac" or "dfrac" or "tfrac" or "cfrac":
                var top = Argument();
                var bottom = Argument();
                row.Add(new(Kind.Fraction, Bracketed(top, IsPlainNumerator(top)) + "/" +
                                           Bracketed(bottom, IsPlainDenominator(bottom))));
                return;
            case "sqrt": row.Add(Root()); return;
            case "binom" or "dbinom" or "tbinom":
                row.Add(new(Kind.Text, $"C({Join(Argument())}, {Join(Argument())})"));
                return;
            case "text" or "textbf" or "textit" or "textrm" or "textsf" or "texttt" or "textnormal" or "mbox" or "hbox":
                row.Add(new(Kind.Text, RawArgument().Replace("\\%", "%").Replace("\\_", "_")));
                return;
            case "mathrm" or "mathbf" or "mathit" or "mathsf" or "mathtt" or "mathcal" or "mathfrak" or "mathscr"
                or "boldsymbol" or "bm" or "underline":
                var styled = Grouped(Argument());
                row.Add(styled.Kind == Kind.Group ? styled with { Kind = Kind.Text } : styled);
                return;
            case "boxed" or "fbox" or "underbrace" or "overbrace": row.Add(Grouped(Argument())); return;
            case "mathbb": row.Add(new(Kind.Letter, Blackboard(Join(Argument())))); return;
            case "operatorname":
                var large = _at < _tex.Length && _tex[_at] == '*';
                if (large) _at++;
                row.Add(new(large ? Kind.Large : Kind.Function, Join(Argument()), Gap: true));
                return;
            case "hat" or "widehat": row.Add(Accented(Argument(), '\u0302')); return;
            case "bar": row.Add(Accented(Argument(), '\u0304')); return;
            // Segoe UI draws the combining arrow of a vector as an empty box. A line above is the other common sign.
            case "overline" or "vec" or "overrightarrow": row.Add(Accented(Argument(), '\u0305')); return;
            case "tilde" or "widetilde": row.Add(Accented(Argument(), '\u0303')); return;
            case "dot": row.Add(Accented(Argument(), '\u0307')); return;
            case "ddot": row.Add(Accented(Argument(), '\u0308')); return;
            case "pmod":
                AddSpace(row);
                row.Add(new(Kind.Text, $"(mod {Join(Argument())})"));
                return;
            case "tag":
                AddSpace(row);
                row.Add(new(Kind.Text, $"({RawArgument()})"));
                return;
            case "label": RawArgument(); return;
            case "hspace":
                RawArgument();
                AddSpace(row);
                return;
            case "xrightarrow":
                var over = Join(Argument(), tight: true);
                row.Add(new(Kind.Relation, over.Length > 0 ? $"→({over})" : "→"));
                return;
            case "not":
                var negated = Join(Argument());
                row.Add(new(Kind.Relation, negated switch
                {
                    "=" => "≠", "∈" => "∉", "≡" => "≢", "⊂" => "⊄", "∃" => "∄", _ => negated + "\u0338"
                }));
                return;
            case "begin": ReadEnvironment(row); return;
            case "end": _broken = true; return;
        }
        // The arguments of an unknown command stay with it.
        start--;
        while (_at < _tex.Length && _tex[_at] == '{' && !_broken) RawArgument();
        row.Add(new(Kind.Text, _tex[start.._at]));
    }

    private void ReadEnvironment(List<Atom> row)
    {
        var start = _at - @"\begin".Length;
        var full = RawArgument();
        var name = full.TrimEnd('*');
        if (_broken) return;
        var brackets = name switch
        {
            "matrix" or "smallmatrix" or "array" => ("", ""),
            "pmatrix" => ("(", ")"),
            "bmatrix" => ("[", "]"),
            "Bmatrix" => ("{", "}"),
            "vmatrix" => ("|", "|"),
            "Vmatrix" => ("‖", "‖"),
            "cases" or "dcases" or "rcases" => ("{ ", " }"),
            "aligned" or "align" or "alignat" or "gathered" or "gather" or "split" or "equation" or "eqnarray"
                or "multline" or "math" or "displaymath" => (null, ""),
            _ => ((string?)"unknown", "")
        };
        var close = $"\\end{{{full}}}";
        if (brackets.Item1 == "unknown")
        {
            var end = _tex.IndexOf(close, _at, StringComparison.Ordinal);
            if (end < 0) (_broken, _at) = (true, _tex.Length);
            else row.Add(new(Kind.Text, _tex[start..(_at = end + close.Length)]));
            return;
        }
        if (name is "array" or "alignat")
        {
            SkipSpaces();
            RawArgument();
        }
        var lines = new List<string>();
        var cells = new List<string>();
        while (!_broken)
        {
            cells.Add(Join(Row(cells: true)));
            if (_at >= _tex.Length) _broken = true;
            else if (_tex[_at] == '&') _at++;
            else
            {
                var last = !Follows(@"\\");
                if (last && !Follows(close)) _broken = true;
                _at += last ? close.Length : 2;
                var filled = cells.Where(cell => cell.Length > 0).ToArray();
                if (filled.Length > 0)
                    lines.Add(brackets.Item1 is null ? string.Join(" ", filled)
                        // f(x) = { x², x > 0; 0, x ≤ 0 }
                        : string.Join(", ", filled.Select(cell => cell.TrimEnd(',', ';', ' '))));
                cells.Clear();
                if (last) break;
                SkipRowSpacing();
            }
        }
        row.Add(brackets.Item1 is { } open
            ? new(Kind.Text, open + string.Join("; ", lines) + brackets.Item2)
            : new(Kind.Group, string.Join("\n", lines)));
    }

    private void AddScript(List<Atom> row, bool up)
    {
        while (row.Count > 0 && row[^1].Kind == Kind.Space) row.RemoveAt(row.Count - 1);
        if (row.Count == 0 || !row[^1].IsFactor && row[^1].Kind != Kind.Close && row[^1].Text != "|")
            row.Add(new(Kind.Text, ""));
        SkipSpaces();
        List<Atom> argument;
        // x^10 and 10^-6 are not strict LaTeX, but their meaning is clear.
        var end = _at < _tex.Length && _tex[_at] is '-' or '+' ? _at + 1 : _at;
        while (end < _tex.Length && char.IsAsciiDigit(_tex[end])) end++;
        if (end > _at && char.IsAsciiDigit(_tex[end - 1]))
        {
            argument = [new(Kind.Number, _tex[_at..end])];
            _at = end;
        }
        else argument = Argument();
        // The same for a word: v_ср.
        if (argument is [{ Text: [>= 'А' and <= 'ё'] } first])
        {
            var start = _at;
            while (_at < _tex.Length && _tex[_at] is >= 'А' and <= 'ё') _at++;
            argument[0] = first with { Text = first.Text + _tex[start.._at] };
        }
        if (_broken) return;

        var text = Join(argument, tight: true);
        if (text.Length == 0) return;
        var target = row[^1];
        if (target.Kind is Kind.Group or Kind.Fraction || up && target.Kind == Kind.Root)
            target = new(Kind.Text, "(" + target.Text + ")");
        if (up && text is "∘" or "°") target = target with { Text = target.Text + "°" };
        else if (up && text.All(c => c is '′' or '*' or '†')) target = target with { Text = target.Text + text };
        else if (Script(text, up) is { } script) target = target with { Text = target.Text + script };
        else if (!up && Limits.Contains(target.Text)) target = target with { Text = $"{target.Text}({text})" };
        else
        {
            var word = text.Length == 1 || text.All(char.IsLetter);
            target = target with
            {
                Text = target.Text + (up ? "^" : "_") + (word || IsWrapped(argument) ? text : $"({text})"),
                Gap = target.Gap || word
            };
        }
        row[^1] = target;
    }

    private Atom Root()
    {
        var index = "";
        SkipSpaces();
        if (_at < _tex.Length && _tex[_at] == '[')
        {
            _at++;
            index = Join(Row(']'), tight: true);
        }
        var body = Argument();
        var atoms = body.Where(a => a.Kind != Kind.Space).ToArray();
        // √x² could be read both ways, so only a number or a letter with an index goes without brackets.
        var simple = atoms is [{ Kind: Kind.Number }] ||
            atoms is [{ Kind: Kind.Letter or Kind.Symbol } letter] && letter.Text.Skip(1).All(Lowered.Contains) ||
            IsWrapped(body) && body[^1].Text.Length == 1;
        var sign = index switch
        {
            "" or "2" => "√",
            "3" => "∛",
            "4" => "∜",
            _ => Script(index, up: true) is { } raised ? raised + "√" : $"√[{index}]"
        };
        return new(Kind.Root, sign + Bracketed(body, simple), Gap: true);
    }

    private static Atom Accented(List<Atom> body, char mark)
    {
        var text = Join(body, tight: true);
        if (text.Length == 0) return new(Kind.Text, "");
        // v₁ takes the mark over v.
        if (char.IsLetter(text[0]) && text.Skip(1).All(Lowered.Contains))
            return new(Kind.Letter, (text[..1] + mark).Normalize() + text[1..]);
        if (mark == '\u0305') return new(Kind.Text, string.Concat(text.Select(c => $"{c}{mark}")));
        return text.All(char.IsLetter) ? new(Kind.Text, text + mark) : Grouped(body);
    }

    private static string Blackboard(string text) => text switch
    {
        "R" => "ℝ", "N" => "ℕ", "Z" => "ℤ", "Q" => "ℚ", "C" => "ℂ", "P" => "ℙ", "H" => "ℍ", _ => text
    };

    /// <summary>One argument: a group in braces, a command or a single character.</summary>
    private List<Atom> Argument()
    {
        SkipSpaces();
        var row = new List<Atom>();
        if (_at < _tex.Length && _tex[_at] == '{')
        {
            _at++;
            return Row('}');
        }
        if (_at < _tex.Length && char.IsAsciiDigit(_tex[_at]))
        {
            row.Add(new(Kind.Number, _tex[_at++].ToString()));
            return row;
        }
        while (row.Count == 0 && !_broken)
        {
            if (_at >= _tex.Length) _broken = true;
            else Next(row);
        }
        return row;
    }

    /// <summary>The source of an argument in braces.</summary>
    private string RawArgument()
    {
        SkipSpaces();
        if (_at >= _tex.Length || _tex[_at] != '{')
        {
            _broken = true;
            return "";
        }
        var start = _at + 1;
        var depth = 0;
        for (; _at < _tex.Length; _at++)
        {
            if (_tex[_at] == '\\') _at++;
            else if (_tex[_at] == '{') depth++;
            else if (_tex[_at] == '}' && --depth == 0) return _tex[start.._at++];
        }
        (_broken, _at) = (true, _tex.Length);
        return "";
    }

    private void SkipSpaces()
    {
        while (_at < _tex.Length && char.IsWhiteSpace(_tex[_at])) _at++;
    }

    /// <summary>\\[2pt] sets the distance to the next line.</summary>
    private void SkipRowSpacing()
    {
        if (_at < _tex.Length && _tex[_at] == '[' && _tex.IndexOf(']', _at) is > 0 and var end) _at = end + 1;
    }

    private bool Follows(string text) => string.CompareOrdinal(_tex, _at, text, 0, text.Length) == 0;

    private static void AddSpace(List<Atom> row)
    {
        if (row.Count > 0 && row[^1].Kind != Kind.Space) row.Add(new(Kind.Space, " "));
    }

    private static void Append(List<Atom> row, string mark)
    {
        if (row.Count > 0 && row[^1].Kind != Kind.Space) row[^1] = row[^1] with { Text = row[^1].Text + mark };
        else row.Add(new(Kind.Text, mark));
    }

    private static Atom Grouped(List<Atom> row)
    {
        var atoms = row.Where(a => a.Kind != Kind.Space).ToArray();
        return atoms.Length switch
        {
            0 => new(Kind.Text, ""),
            1 => atoms[0],
            _ => new(Kind.Group, Join(row))
        };
    }

    private static string Bracketed(List<Atom> row, bool plain) => plain ? Join(row) : "(" + Join(row) + ")";

    /// <summary>The whole row is already in one pair of brackets or in |x|.</summary>
    private static bool IsWrapped(List<Atom> row)
    {
        if (row.Count < 2) return false;
        if (row[0].Text == "|" && row[^1].Text.StartsWith('|')) return row.Count(a => a.Text.StartsWith('|')) == 2;
        if (row[0].Kind != Kind.Open || row[^1].Kind != Kind.Close) return false;
        var depth = 0;
        for (var i = 0; i < row.Count - 1; i++)
        {
            if (row[i].Kind == Kind.Open) depth++;
            else if (row[i].Kind == Kind.Close) depth--;
            if (depth == 0) return false;
        }
        return true;
    }

    private static bool IsPlainNumerator(List<Atom> row)
    {
        if (IsWrapped(row)) return true;
        var depth = 0;
        for (var i = row.Count > 1 && row[0].Text is "-" or "+" ? 1 : 0; i < row.Count; i++)
        {
            var atom = row[i];
            if (atom.Kind == Kind.Open) depth++;
            else if (atom.Kind == Kind.Close) depth--;
            // What stands inside brackets, like in f(x+1), is already kept together.
            else if (depth == 0 && atom.Kind is not (Kind.Number or Kind.Letter or Kind.Symbol or Kind.Root or Kind.Space) &&
                     (atom.Kind != Kind.Text || atom.Text.Contains(' '))) return false;
        }
        return true;
    }

    private static bool IsPlainDenominator(List<Atom> row)
    {
        // g(x) is a function, while x(x+1) is a product and needs brackets.
        if (IsWrapped(row) || row is [{ Text: ['f' or 'g' or 'F' or 'G' or 'P' or 'φ' or 'ψ', ..] }, _, ..] &&
            IsWrapped(row[1..])) return true;
        var atoms = row.Where(a => a.Kind != Kind.Space).ToArray();
        return atoms switch
        {
            [{ Kind: Kind.Number or Kind.Letter or Kind.Symbol or Kind.Root }] => true,
            [{ Kind: Kind.Text } text] => !text.Text.Contains(' '),
            // dy/dx and Δx/Δt
            [{ Text: "d" or "∂" or "Δ" or "δ" }, { Kind: Kind.Letter or Kind.Symbol }] => true,
            _ => false
        };
    }

    private static string Join(List<Atom> row, bool tight = false)
    {
        var text = new StringBuilder();
        Atom? previous = null;
        var space = false;
        var spaced = false; // The space before a binary operator is repeated after it.
        for (var i = 0; i < row.Count; i++)
        {
            var atom = row[i];
            if (atom.Kind == Kind.Space)
            {
                space = true;
                continue;
            }
            var value = atom.Text;
            var mixed = false;
            if (atom.Kind == Kind.Fraction)
            {
                Atom? next = null;
                for (var j = i + 1; j < row.Count && next is null; j++)
                    if (row[j].Kind != Kind.Space) next = row[j];
                // 2 1/3 is a mixed number, but (1/2)x and x(a/b) need brackets.
                mixed = previous is { Kind: Kind.Number } && value.All(c => char.IsAsciiDigit(c) || c == '/');
                var follows = previous is { Kind: Kind.Close } or { Text: "/" or ":" or "÷" } ||
                    previous is { IsFactor: true, Kind: not (Kind.Large or Kind.Text) };
                var precedes = next is { Kind: Kind.Open } or { IsFactor: true, Kind: not Kind.Text };
                if (!mixed && (follows || precedes)) value = "(" + value + ")";
            }
            if (previous is { } last)
            {
                var gap = mixed || NeedsGap(last, atom, space, spaced, tight);
                if (gap) text.Append(' ');
                if (atom.Kind == Kind.Binary)
                    spaced = gap && !(last.Kind is Kind.Open or Kind.Operator or Kind.Relation or Kind.Binary or Kind.Comma);
            }
            else if (atom.Kind == Kind.Binary) spaced = false;
            text.Append(value);
            previous = atom;
            space = false;
        }
        return text.ToString();
    }

    private static bool NeedsGap(Atom last, Atom atom, bool space, bool spaced, bool tight)
    {
        if (last.Kind is Kind.Break or Kind.Open || atom.Kind is Kind.Break or Kind.Close or Kind.Comma) return false;
        if (last.Gap && atom.IsFactor || atom.Kind == Kind.Function && (last.IsFactor || last.Kind == Kind.Close) ||
            atom.Kind == Kind.Root && char.IsLetterOrDigit(atom.Text[0]) && last.IsFactor ||
            // lim(x→0) (x+1)
            last.Kind == Kind.Large && last.Text.EndsWith(')') && atom.Kind == Kind.Open) return true;
        if (tight) return false;
        if (last.Kind == Kind.Relation || atom.Kind == Kind.Relation) return true;
        if (last.Kind == Kind.Binary) return spaced;
        // The space after \alpha only ends the command.
        if (last.Kind == Kind.Symbol && atom.IsFactor && atom.Kind is not (Kind.Text or Kind.Large)) return false;
        return space;
    }

    private static string Tidy(string text)
    {
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Replace(" \n", "\n").Replace("\n ", "\n").Trim();
    }

    private static Dictionary<string, Atom> CreateSymbols()
    {
        var symbols = new Dictionary<string, Atom>();
        void Add(Kind kind, string pairs, bool gap = false)
        {
            var words = pairs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < words.Length; i += 2) symbols[words[i]] = new(kind, words[i + 1], gap);
        }
        void AddNames(Kind kind, string names)
        {
            foreach (var name in names.Split(' ')) symbols[name] = new(kind, name, Gap: true);
        }

        Add(Kind.Symbol, "alpha α beta β gamma γ delta δ epsilon ε varepsilon ε zeta ζ eta η theta θ vartheta ϑ iota ι " +
            "kappa κ lambda λ mu μ nu ν xi ξ omicron ο pi π varpi ϖ rho ρ varrho ρ sigma σ varsigma ς tau τ upsilon υ " +
            "phi φ varphi φ chi χ psi ψ omega ω Gamma Γ Delta Δ Theta Θ Lambda Λ Xi Ξ Pi Π Sigma Σ Upsilon Υ Phi Φ " +
            "Psi Ψ Omega Ω partial ∂ nabla ∇ hbar ℏ ell ℓ forall ∀ exists ∃ nexists ∄ neg ¬ lnot ¬ angle ∠ triangle △");
        Add(Kind.Text, "infty ∞ emptyset ∅ varnothing ∅ prime ′ degree ° dagger † ldots … dots … cdots … dotsc … " +
            "dotsb … vdots ⋮ ddots ⋱ therefore ∴ because ∵ checkmark ✓ square □ blacksquare ■ backslash \\ Re Re Im Im");
        Add(Kind.Large, "sum ∑ prod ∏ int ∫ iint ∬ iiint ∭ oint ∮ bigcup ⋃ bigcap ⋂", gap: true);
        AddNames(Kind.Large, "lim max min sup inf limsup liminf");
        AddNames(Kind.Function, "sin cos tan cot sec csc tg ctg arcsin arccos arctan arctg arcctg sinh cosh tanh coth " +
            "sh ch th cth ln log lg exp det dim ker gcd arg deg rank sgn");
        Add(Kind.Function, "bmod mod mod mod Pr P", gap: true);
        Add(Kind.Relation, "le ≤ leq ≤ leqslant ≤ ge ≥ geq ≥ geqslant ≥ lt < gt > ne ≠ neq ≠ approx ≈ equiv ≡ sim ∼ " +
            "simeq ≃ cong ≅ propto ∝ ll ≪ gg ≫ to → rightarrow → longrightarrow → gets ← leftarrow ← leftrightarrow ↔ " +
            "Rightarrow ⇒ implies ⇒ Longrightarrow ⇒ Leftarrow ⇐ impliedby ⇐ Leftrightarrow ⇔ iff ⇔ mapsto ↦ " +
            "rightleftharpoons ⇌ uparrow ↑ downarrow ↓ in ∈ notin ∉ ni ∋ subset ⊂ subseteq ⊆ supset ⊃ supseteq ⊇ " +
            "perp ⊥ parallel ∥ mid | vdash ⊢ models ⊨ land ∧ wedge ∧ lor ∨ vee ∨ cup ∪ cap ∩ setminus ∖ colon :");
        Add(Kind.Binary, "cdot · times × div ÷ pm ± mp ∓ circ ∘ ast * star * bullet • oplus ⊕ otimes ⊗");
        Add(Kind.Open, "langle ⟨ lfloor ⌊ lceil ⌈ lbrace { lbrack [ lvert | lVert ‖");
        Add(Kind.Close, "rangle ⟩ rfloor ⌋ rceil ⌉ rbrace } rbrack ] rvert | rVert ‖");
        Add(Kind.Operator, "vert | Vert ‖");
        foreach (var name in "quad qquad enspace thinspace space".Split(' ')) symbols[name] = new(Kind.Space, " ");
        return symbols;
    }
}
