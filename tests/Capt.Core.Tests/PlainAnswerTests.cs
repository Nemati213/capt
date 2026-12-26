using Capt.Core;

namespace Capt.Core.Tests;

public class PlainAnswerTests
{
    [Theory]
    [InlineData(@"\frac{x^2}{2}", "x²/2")]
    [InlineData(@"\sqrt{2}", "√2")]
    [InlineData(@"\sqrt{x+1}", "√(x+1)")]
    [InlineData(@"\sqrt{x^2}", "√(x²)")]
    [InlineData(@"\sqrt[3]{x}", "∛x")]
    [InlineData(@"\sqrt[n]{x_1}", "ⁿ√x₁")]
    [InlineData(@"x_{1,2} = \frac{-b \pm \sqrt{b^2 - 4ac}}{2a}", "x₁,₂ = (-b ± √(b² - 4ac))/(2a)")]
    [InlineData(@"\frac{1}{2}x", "(1/2)x")]
    [InlineData(@"\frac12 mv^2", "(1/2) mv²")]
    [InlineData(@"2\frac{1}{3}", "2 1/3")]
    [InlineData(@"a/\frac{b}{c}", "a/(b/c)")]
    [InlineData(@"\left(\frac{a}{b}\right)^2", "(a/b)²")]
    [InlineData(@"\frac{a}{b}^2", "(a/b)²")]
    [InlineData(@"\frac{\frac{a}{b}}{c}", "(a/b)/c")]
    [InlineData(@"\frac{a+b}{(c+d)}", "(a+b)/(c+d)")]
    [InlineData(@"\frac{(a+b)(c+d)}{x(x+1)}", "(a+b)(c+d)/(x(x+1))")]
    [InlineData(@"\frac{f'(x)}{g'(x)}", "f′(x)/g′(x)")]
    [InlineData(@"\frac{d^2y}{dx^2}", "d²y/dx²")]
    [InlineData(@"\frac{\partial f}{\partial x}", "∂f/∂x")]
    [InlineData(@"\int_0^1 x^2 \, dx", "∫₀¹ x² dx")]
    [InlineData(@"\int \frac{1}{x} dx = \ln|x| + C", "∫ (1/x) dx = ln|x| + C")]
    [InlineData(@"\sum_{k=0}^{\infty} \frac{x^k}{k!} = e^x", "∑ₖ₌₀^∞ xᵏ/k! = eˣ")]
    [InlineData(@"\lim_{x \to 0} \frac{\sin x}{x} = 1", "lim(x→0) (sin x)/x = 1")]
    [InlineData(@"\lim_{n\to\infty}\left(1+\frac{1}{n}\right)^{n}", "lim(n→∞) (1+1/n)ⁿ")]
    [InlineData(@"\int_0^{2\pi} r\,dr", "∫₀^(2π) r dr")]
    [InlineData(@"e^{-x^2/2}", "e^(-x²/2)")]
    [InlineData(@"10^{-6}", "10⁻⁶")]
    [InlineData(@"10^-6", "10⁻⁶")]
    [InlineData(@"x^10", "x¹⁰")]
    [InlineData(@"\sin^2 x+\cos^2x = 1", "sin² x+cos² x = 1")]
    [InlineData(@"\log_{2}8", "log₂ 8")]
    [InlineData(@"2\pi r", "2πr")]
    [InlineData(@"\alpha + \beta \le \gamma", "α + β ≤ γ")]
    [InlineData(@"a\cdot b \cdot c", "a·b · c")]
    [InlineData(@"x \in \mathbb{R}^n", "x ∈ ℝⁿ")]
    [InlineData(@"90^\circ C", "90° C")]
    [InlineData(@"H_2O", "H₂O")]
    [InlineData(@"{}^{14}C", "¹⁴C")]
    [InlineData(@"v_{ср}t", "v_ср t")]
    [InlineData(@"v_ср = 5\,\text{м/с}", "v_ср = 5 м/с")]
    [InlineData(@"f^{(n)}(x)", "f⁽ⁿ⁾(x)")]
    [InlineData(@"|x|^2 \ne 0", "|x|² ≠ 0")]
    [InlineData(@"\{1; 2\}", "{1; 2}")]
    [InlineData(@"\binom{n}{k}", "C(n, k)")]
    [InlineData(@"\hat{y}_i", "ŷᵢ")]
    [InlineData(@"\vec{F_1} = m\vec{a}", "F\u0305₁ = ma\u0305")]
    [InlineData(@"|\overrightarrow{AB}| = \bar{x}", "|A\u0305B\u0305| = x\u0304")]
    [InlineData(@"\begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}^T", "(1, 2; 3, 4)ᵀ")]
    [InlineData(@"f(x) = \begin{cases} x^2, & x > 0 \\ 0, & x \le 0 \end{cases}", "f(x) = { x², x > 0; 0, x ≤ 0 }")]
    [InlineData(@"\begin{aligned} a &= b + c \\[2pt] &= d \end{aligned}", "a = b + c\n= d")]
    [InlineData(@"\boxed{x = 5}", "x = 5")]
    [InlineData(@"P(A \mid B)", "P(A | B)")]
    [InlineData(@"a \not= b", "a ≠ b")]
    // Unknown commands keep their arguments.
    [InlineData(@"\ce{H2O} + x^2", @"\ce{H2O} + x²")]
    [InlineData(@"\begin{tikzcd} A \arrow{r} & B \end{tikzcd}", @"\begin{tikzcd} A \arrow{r} & B \end{tikzcd}")]
    public void FormulaBecomesText(string tex, string expected)
    {
        Assert.Equal(expected, PlainAnswer.From($"${tex}$"));
        Assert.Equal(expected, PlainAnswer.From($"$$\n{tex}\n$$"));
        Assert.Equal($"Ответ: {expected}.", PlainAnswer.From($@"Ответ: \({tex}\)."));
        Assert.Equal(expected, PlainAnswer.From($@"\[ {tex} \]"));
    }

    [Theory]
    [InlineData("**важно**", "важно")]
    [InlineData("***очень*** *важно* и _тоже_, __вот это__", "очень важно и тоже, вот это")]
    [InlineData("**Ответ: $x^2$**", "Ответ: x²")]
    [InlineData("**жирный с *курсивом* внутри**", "жирный с курсивом внутри")]
    [InlineData("## Решение ##", "Решение")]
    [InlineData("### **1. Шаг**", "1. Шаг")]
    [InlineData("- раз\n* два\n  - три\n1. четыре", "• раз\n• два\n  • три\n1. четыре")]
    [InlineData("- [ ] нет\n- [x] да", "☐ нет\n✓ да")]
    [InlineData("> цитата\n> > глубже", "цитата\nглубже")]
    [InlineData("до\n\n---\n\nпосле", "до\n\n\n\nпосле")]
    [InlineData("Код `a_b*c*` и ``x`y``", "Код a_b*c* и x`y")]
    [InlineData("[сайт](https://a.b/c_d_e) и <https://x.y>", "сайт (https://a.b/c_d_e) и https://x.y")]
    [InlineData("[**раз**](http://a.b/(c))", "раз (http://a.b/(c))")]
    [InlineData("| Имя | Знач. |\n|:--|--:|\n| **a** | $x^2$ |\n| b<br>c | |\nконец", "Имя | Знач.\na | x²\nb c |\nконец")]
    [InlineData(@"2\*3 и snake\_case, 5\$", "2*3 и snake_case, 5$")]
    [InlineData("H<sub>2</sub>O, x<sup>2</sup><br>дальше", "H₂O, x²\nдальше")]
    [InlineData(@"Ответ: \frac{x^2}{2} \cdot \alpha_1", "Ответ: x²/2 · α₁")]
    [InlineData("Дано $x$, найти $y$-координату", "Дано x, найти y-координату")]
    [InlineData("$ \\frac{1}{2} $ и $5$", "1/2 и 5")]
    [InlineData("раз\r\n**два**\r\n", "раз\nдва")]
    public void MarkdownBecomesText(string markdown, string expected) =>
        Assert.Equal(expected, PlainAnswer.From(markdown));

    [Theory]
    [InlineData("Обычный текст.\nВторая строка: 2 + 2 = 4")]
    [InlineData("2*3*4, 2**3**2, a * b * c, x**2 + y**2")]
    [InlineData("snake_case_name, __init__, _private и file_name_v2.txt")]
    [InlineData("Цена $5 и $10, от $5 до $7, US$5")]
    [InlineData("Цена 5$, 10$ и 15 $")]
    [InlineData("$HOME/bin и $PATH")]
    [InlineData(@"C:\Users\nu\times\_a_b_ и \\server\share\*, %TEMP%\a_b_c, .\alpha\beta")]
    [InlineData(@"Перевод строки \n, регулярное выражение \d+\s*")]
    [InlineData("https://a.b/c_d_e?x=*y*")]
    [InlineData("|x| = |y|\nмассив[0] и [1]")]
    [InlineData("> 5 и < 10, a < b > c")]
    [InlineData("-5 градусов, #5 в списке, C# и F#")]
    [InlineData(@"Незнакомое \foo{x} и оборванное \frac{x^2}{")]
    [InlineData(@"Лишняя скобка $\frac{x}{2}}$ и $x_{1$")]
    [InlineData("Незакрытое **важно и `код")]
    public void OtherTextStaysAsItIs(string text) => Assert.Equal(text, PlainAnswer.From(text));

    [Fact]
    public void CodeBlocksStayAsTheyAre()
    {
        const string code = "def f(*args, **kw):\n    # **не** заголовок\n    return r\"\\frac{1}{2}\" + '$x$' + `__a__`\n\n    | a | b |";
        Assert.Equal($"Вот:\n{code}\nи всё", PlainAnswer.From($"**Вот:**\n```python\n{code}\n```\n_и всё_"));
        Assert.Equal(code, PlainAnswer.From($"~~~~\n{code}\n~~~~"));
        // The provider stopped before the end of the code.
        Assert.Equal(code, PlainAnswer.From($"```\n{code}"));
        Assert.Equal("x²", PlainAnswer.From("```math\nx^2\n```"));
    }

    private const string Streamed = """
        ## Решение

        **Дано:** функция $f(x) = \frac{x^2}{2}$ и *точка* `x_0 = 1`.

        1. Производная: \( f'(x) = x \)
        2. Значение [по ссылке](https://example.com/a_b):

        $$
        \int_0^1 \frac{x^2}{2} \, dx = \frac{1}{6}
        $$

        | Имя | Значение |
        |-----|----------|
        | **a** | $\sqrt{2}$ |

        ```python
        y = x ** 2 * a_b
        ```

        - Итог: \frac{1}{6} и H<sub>2</sub>O
        - Цена $5 и ещё

        **Ответ: $\frac{1}{6}$**
        """;

    [Fact]
    public void GrowingAnswerOnlyAddsText()
    {
        var text = Streamed.ReplaceLineEndings("\n");
        var final = PlainAnswer.From(text);
        Assert.Contains("функция f(x) = x²/2 и точка x_0 = 1.", final);
        Assert.Contains("∫₀¹ (x²/2) dx = 1/6", final);
        Assert.EndsWith("Ответ: 1/6", final);
        for (var length = 1; length <= text.Length; length++)
        {
            var shown = PlainAnswer.From(text[..length], growing: true);
            Assert.True(final.StartsWith(shown, StringComparison.Ordinal), $"После {length} знаков:\n{shown}");
        }
        Assert.Equal(final, PlainAnswer.From(text + "\n", growing: true));
    }

    [Theory]
    [InlineData(@"Ответ: $\frac{x^2}{", "Ответ:")]
    [InlineData(@"Ответ: \frac{x^2}{", "Ответ:")]
    [InlineData(@"Ответ: \[ x +", "Ответ:")]
    [InlineData(@"Ответ: $$ x +", "Ответ:")]
    [InlineData(@"Ответ: \begin{cases} x", "Ответ:")]
    [InlineData("Это **важ", "Это важ")]
    [InlineData("Это **важно*", "Это важно")]
    [InlineData("Код `a_b", "Код a_b")]
    [InlineData("Текст\n##", "Текст")]
    [InlineData("Текст\n| Имя | Зна", "Текст")]
    [InlineData("Стоит $5 за штуку", "Стоит $5 за штуку")]
    // A blank line ends a formula, so the text is not held back forever.
    [InlineData("Скобка \\[ осталась\n\nдальше", "Скобка \\[ осталась\n\nдальше")]
    public void UnfinishedPartWaits(string text, string expected) =>
        Assert.Equal(expected, PlainAnswer.From(text, growing: true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheDisplayChangesTheAnswer(bool stealth)
    {
        const string answer = "**Ответ:** $\\frac{x^2}{2}$";
        var harness = new Harness();
        harness.Settings.Current.StealthMode = stealth;
        harness.Settings.Current.ActiveProfile.MemoryTurns = 3;
        var release = new TaskCompletionSource<string>();
        harness.Client.Stream = async (stream, token) =>
        {
            stream!.Append(answer[..^4]);
            return await release.Task.WaitAsync(token);
        };
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var send = session.SendAsync();
        for (var i = 0; i < 200 && session.StreamingAnswer is null; i++) await Task.Delay(10);
        Assert.Equal(answer[..^4], session.StreamingAnswer);
        Assert.Equal("Ответ:", session.ResultText);
        release.SetResult(answer);
        await send;
        Assert.Equal(answer, session.Answer);
        Assert.Equal("Ответ: x²/2", session.ResultText);

        // The next requests get the original too.
        harness.Client.Stream = null;
        harness.Client.Respond = () => "готово";
        var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.Equal(answer, harness.Client.Options[^1]?.FollowUp?.Answer);
        await session.AskAsync("Почему?", new(ApiProvider.Gemini, "speech", "Инструкция"), () => { });
        Assert.Contains(harness.Client.Options[^1]!.History, turn => turn.Answer == answer);
    }

    [Fact]
    public async Task ErrorIsShownWithoutChanges()
    {
        var harness = new Harness();
        harness.Client.Respond = () => throw new ProviderException("Модель **a_b** недоступна: $x$");
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.SendAsync();
        Assert.Equal(session.ErrorMessage, session.ResultText);
        Assert.Contains("**a_b**", session.ResultText);
    }

    [Fact]
    public void HostileTextNeitherFailsNorHangs()
    {
        var pieces = new[] { "{", "$", "\\frac{", "\\sqrt", "[", "*", "`", "\\[", "^", "_", "|", "<", "\\begin{cases}", "$x^", "**a ", "\uE000", "\uE0005\uE001" };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var piece in pieces)
        {
            var text = string.Concat(Enumerable.Repeat(piece, 5_000 / piece.Length));
            foreach (var variant in new[] { text, $"${text}$", $"\\[{text}\\]" })
            {
                PlainAnswer.From(variant);
                PlainAnswer.From(variant, growing: true);
            }
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Equal("\uE0000\uE001 важно", PlainAnswer.From("\uE0000\uE001 **важно**"));
        Assert.Equal("a\0b²", PlainAnswer.From("$a\0b^2$"));
    }
}
