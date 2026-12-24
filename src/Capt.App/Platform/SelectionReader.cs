using System.Diagnostics;
using System.Windows.Automation;

namespace Capt.App.Platform;

/// <summary>Either the selected text or the reason it could not be read. The reason never quotes the text.</summary>
internal readonly record struct SelectionRead(string? Text, string? Problem = null);

/// <summary>
/// Reads the text selected in the active program through UI Automation, only when a command asks for it.
/// The clipboard and the keyboard are never touched.
/// </summary>
internal sealed class SelectionReader(Func<AutomationElement?>? focused = null, Func<IntPtr>? foreground = null)
{
    internal const string Password = "Текст из поля пароля Capt не читает.";
    internal const string NotFound = "Выделенный текст не найден. Если он выделен, скопируйте его по Ctrl+C и добавьте из буфера обмена.";
    internal const string NoResponse = "Программа не ответила на запрос текста. Повторите позже.";

    // Chromium turns its accessibility tree on after the first question and answers a moment later.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1.5), Pause = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    private readonly Func<AutomationElement?> _focused = focused ?? (() => AutomationElement.FocusedElement);
    private readonly Func<IntPtr> _foreground = foreground ?? Native.GetForegroundWindow;
    private Task<SelectionRead> _work = Task.FromResult(default(SelectionRead));
    private bool _waiting;

    /// <summary>Returns null for a repeated press while the previous read is still running.</summary>
    public async Task<SelectionRead?> ReadAsync()
    {
        if (_waiting) return null;
        // A program that hangs keeps its worker thread, so do not start another one until it returns.
        if (!_work.IsCompleted) return new(null, NoResponse);
        _waiting = true;
        try
        {
            var window = _foreground();
            _work = Task.Run(() => Read(window));
            return await Task.WhenAny(_work, Task.Delay(Limit)) == _work ? await _work : new(null, NoResponse);
        }
        finally { _waiting = false; }
    }

    private SelectionRead Read(IntPtr window)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var read = Attempt();
            // The user has moved on to another program. Its selection was not asked for.
            if (_foreground() != window) return new(null, NotFound);
            if (read is { } result) return result;
            if (clock.Elapsed >= Patience) return new(null, NotFound);
            Thread.Sleep(Pause);
        }
    }

    private SelectionRead? Attempt()
    {
        try
        {
            // Focus can sit on a link or a button inside the document that owns the selection.
            for (var element = _focused(); element is not null; element = TreeWalker.ControlViewWalker.GetParent(element))
            {
                if (element.Current.IsPassword) return new(null, Password);
                if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) continue;
                var parts = ((TextPattern)pattern).GetSelection().Select(range => Clean(range.GetText(-1)))
                    .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
                if (parts.Length > 0) return new(string.Join(Environment.NewLine, parts));
            }
        }
        catch (Exception)
        {
            // The other program answers these calls and can fail with any error, for example while it closes.
        }
        return null;
    }

    /// <summary>Programs end lines with CR, LF or both, and put U+FFFC in place of pictures.</summary>
    internal static string Clean(string text) =>
        text.Replace("\uFFFC", "").ReplaceLineEndings(Environment.NewLine);
}
