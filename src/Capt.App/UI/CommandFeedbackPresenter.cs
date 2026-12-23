using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// Reports what a keyboard command did, or why it could not run. Texts never contain answers, transcripts or keys.
/// While Capt is hidden nothing is shown, and a result that arrives later is dropped rather than kept for later.
/// </summary>
internal sealed class CommandFeedbackPresenter : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly WindowPrivacy _privacy;
    private FeedbackToast? _toast;

    public CommandFeedbackPresenter(ISettingsStore settings, WindowPrivacy? privacy = null)
    {
        _settings = settings;
        _privacy = privacy ?? WindowPrivacy.Current;
        _privacy.Changed += OnPrivacyChanged;
    }

    /// <summary>The last text actually shown, for tests and accessibility checks.</summary>
    public string? LastShown { get; private set; }

    public void Report(string? text, bool error = false)
    {
        if (_settings.Current.StealthMode || string.IsNullOrWhiteSpace(text) || _privacy.Hidden) return;
        var mode = _settings.Current.CommandFeedback;
        if (mode == CommandFeedback.Off || (mode == CommandFeedback.ErrorsOnly && !error)) return;
        _toast ??= new FeedbackToast();
        if (_toast.Display(text, error)) LastShown = text;
    }

    public void Dismiss() => _toast?.Dismiss();

    private void OnPrivacyChanged()
    {
        if (_privacy.Hidden) _toast?.Dismiss();
    }

    public void Dispose()
    {
        _privacy.Changed -= OnPrivacyChanged;
        _toast?.Close();
        _toast = null;
    }
}

/// <summary>A short protected message above the notification area. It never takes focus or the mouse.</summary>
internal sealed class FeedbackToast : Window
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(2.5), ErrorDuration = TimeSpan.FromSeconds(4);
    private readonly TextBlock _text = new()
    {
        TextWrapping = TextWrapping.Wrap, FontSize = 13, MaxWidth = 340, VerticalAlignment = VerticalAlignment.Center
    };
    // Decorative: the text itself says whether the command ran.
    private readonly TextBlock _mark = new()
    {
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Margin = new Thickness(0, 1, 10, 0),
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly Border _frame;
    private readonly DispatcherTimer _timer = new();

    public FeedbackToast()
    {
        Title = "Capt";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        AutomationProperties.SetName(_mark, "");
        var row = new DockPanel();
        row.Children.Add(_mark);
        row.Children.Add(_text);
        _frame = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 16, 10), BorderThickness = new Thickness(1), Child = row };
        _frame.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Content = _frame;
        _timer.Tick += (_, _) => Dismiss();
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = Native.GetWindowLongPtr(handle, Native.GwlExStyle).ToInt64() |
                        Native.WsExNoActivate | Native.WsExTransparent | Native.WsExToolWindow;
            Native.SetWindowLongPtr(handle, Native.GwlExStyle, new IntPtr(style));
        };
    }

    public string Text => _text.Text;

    internal void SetMessage(string text, bool error)
    {
        _text.Text = text;
        _mark.Text = error ? "\uE783" : "\uE930";
        _mark.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorBrush" : "SuccessBrush");
        _frame.SetResourceReference(Border.BorderBrushProperty, error ? "ErrorBrush" : "ControlBorderBrush");
    }

    public bool Display(string text, bool error)
    {
        SetMessage(text, error);
        if (!IsVisible && !WindowPrivacy.Current.TryShow(this)) return false;
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - ActualWidth - 12);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 12);
        _timer.Stop();
        _timer.Interval = error ? ErrorDuration : Duration;
        _timer.Start();
        return true;
    }

    public void Dismiss()
    {
        _timer.Stop();
        if (IsVisible) Hide();
    }
}
