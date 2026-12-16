using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Capt.App.UI;

internal partial class LineReaderWindow : Window
{
    private readonly TextBox _body;
    private readonly DispatcherTimer _paging = new() { Interval = TimeSpan.FromSeconds(2) };
    public int CharacterIndex { get; private set; }

    public LineReaderWindow(TextBox body, int start)
    {
        InitializeComponent();
        _body = body;
        _paging.Tick += (_, _) =>
        {
            if (NextLine.IsEnabled) Move(1);
            else { SetLine(0); StopPaging(); }
        };
        Closed += (_, _) => StopPaging();
        SetLine(Math.Max(0, body.GetLineIndexFromCharacterIndex(Math.Clamp(start, 0, body.Text.Length))));
    }

    private void SetLine(int requested)
    {
        var count = _body.LineCount;
        if (count < 1) return;
        var line = Math.Clamp(requested, 0, count - 1);
        CharacterIndex = _body.GetCharacterIndexFromLineIndex(line);
        HintText.Text = _body.GetLineText(line).TrimEnd('\r', '\n');
        LineNumber.Text = $"{line + 1} / {count}";
        PrevLine.IsEnabled = line > 0;
        NextLine.IsEnabled = line < count - 1;
        AutoPage.IsEnabled = count > 1;
    }

    private void Move(int delta) => SetLine(_body.GetLineIndexFromCharacterIndex(CharacterIndex) + delta);
    private void OnNext(object sender, RoutedEventArgs e) { StopPaging(); Move(1); }
    private void OnPrevious(object sender, RoutedEventArgs e) { StopPaging(); Move(-1); }
    private void OnAutoPage(object sender, RoutedEventArgs e)
    {
        if (_paging.IsEnabled) { StopPaging(); return; }
        AutoPage.Content = "Остановить";
        _paging.Start();
    }

    private void StopPaging()
    {
        _paging.Stop();
        AutoPage.Content = "Автолистание";
    }
    private void OnReaderKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left or Key.Up: OnPrevious(sender, e); break;
            case Key.Right or Key.Down: OnNext(sender, e); break;
            case Key.Escape: Close(); break;
            default: return;
        }
        e.Handled = true;
    }
}
