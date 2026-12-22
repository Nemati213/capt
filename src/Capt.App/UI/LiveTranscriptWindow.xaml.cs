using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Capt.App.Platform;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class LiveTranscriptWindow : CaptWindow
{
    private readonly RecordingSession _recording;

    private DisplayAnswer? _answer;

    internal void SetContent(DisplayAnswer? answer, TextOutputSettings style, bool keepScroll = false)
    {
        if (IsVisible && (_answer is null) != (answer is null)) Hide();
        _answer = answer;
        Title = "Capt · " + (answer?.Label ?? "Расшифровка");
        Transcript.FontSize = style.Size(14);
        if (style.Tint == TextTint.Automatic)
        {
            Transcript.ClearValue(BackgroundProperty);
            // Follow theme changes without changing the profile's own opacity.
            var automatic = new SolidColorBrush { Opacity = style.Alpha() };
            BindingOperations.SetBinding(automatic, SolidColorBrush.ColorProperty, new Binding("Foreground.Color") { Source = this });
            Transcript.Foreground = automatic;
        }
        else
        {
            Transcript.Background = style.Tint == TextTint.Black ? Brushes.White : new SolidColorBrush(Color.FromRgb(32, 37, 45));
            var foreground = OutputStyle.BrushFor(style.Tint, Transcript.Foreground).Clone();
            foreground.Opacity = style.Alpha();
            Transcript.Foreground = foreground;
        }
        if (answer is not null)
        {
            Status.Text = answer.Label;
            var offset = Transcript.VerticalOffset;
            Transcript.Text = answer.Text;
            if (keepScroll) Transcript.ScrollToVerticalOffset(offset);
            else Transcript.ScrollToHome();
        }
    }

    public void Display(DisplayAnswer? answer, TextOutputSettings style)
    {
        SetContent(answer, style);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!WindowPrivacy.Current.TryShow(this)) return;
        WindowPlacement.FitToWorkArea(this);
        if (Monitors.UnderCursor() is { } monitor)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (!Native.GetWindowRect(handle, out var rect)) return;
            var (x, y) = AnswerPosition.For(style.Placement()).Origin(monitor.WorkArea,
                rect.Right - rect.Left, rect.Bottom - rect.Top);
            Native.SetWindowPos(handle, IntPtr.Zero, x, y, rect.Right - rect.Left, rect.Bottom - rect.Top,
                Native.SwpNoActivate | Native.SwpNoZOrder);
            WindowPlacement.FitToWorkArea(this);
        }
    }

    public LiveTranscriptWindow(RecordingSession recording, ISettingsStore settings)
    {
        _recording = recording;
        InitializeComponent();
        WindowPlacement.Attach(this, "CaptLiveTranscript", settings);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                if (_answer is not null) return;
                recording.TranscriptChanged += UpdateText;
                recording.Changed += UpdateStatus;
                UpdateStatus();
                UpdateText(null);
            }
            else
            {
                recording.TranscriptChanged -= UpdateText;
                recording.Changed -= UpdateStatus;
                Transcript.Clear();
                _answer = null;
            }
        };
    }

    private void UpdateStatus() => Status.Text = "Расшифровка · " + _recording.Status;

    private void UpdateText(string? phrase)
    {
        var follow = Transcript.VerticalOffset + Transcript.ViewportHeight >= Transcript.ExtentHeight - 1;
        if (phrase is null) Transcript.Text = _recording.CurrentTranscript;
        else Transcript.AppendText(phrase);
        if (follow || phrase is null) Transcript.ScrollToEnd();
    }
}
