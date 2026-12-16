using System.Windows;
using Capt.Core;

namespace Capt.App.UI;

internal sealed class AnswerWindow : CaptWindow
{
    public AnswerWindow(CaptureSession session, ISettingsStore settings, TickerPresenter ticker)
    {
        Title = "Ответ модели — Capt";
        Width = 420;
        Height = 280;
        MinWidth = 280;
        MinHeight = 160;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Content = new AnswerView { Ticker = ticker, Margin = new Thickness(16) };
        DataContext = session;
        WindowPlacement.Attach(this, "CaptAnswer", settings);
    }
}
