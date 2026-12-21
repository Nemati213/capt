using System.Windows;
using Capt.Core;

namespace Capt.App.UI;

internal sealed class AnswerWindow : CaptWindow
{
    public AnswerWindow(CaptureSession session, ISettingsStore settings, TickerPresenter ticker, ICaptCommands? commands = null)
    {
        Title = "Ответ модели — Capt";
        Width = 420;
        Height = 280;
        MinWidth = 280;
        MinHeight = 160;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Content = new AnswerView { Ticker = ticker, Commands = commands, Margin = new Thickness(12, 8, 12, 8) };
        DataContext = session;
        WindowPlacement.Attach(this, "CaptAnswer", settings);
    }
}
