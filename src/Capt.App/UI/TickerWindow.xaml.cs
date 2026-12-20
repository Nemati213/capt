using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.UI;

internal partial class TickerWindow : Window
{
    private readonly CaptureSession _session;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _elapsed = new();
    private double _offset;
    private double _secondsAtEnd;

    public TickerWindow(CaptureSession session, string answer)
    {
        _session = session;
        InitializeComponent();
        TickerText.Text = Regex.Replace(answer, @"\s+", " ").Trim();
        PlaceAboveClock();
        WindowPlacement.AddCloseShortcut(this);
        _timer.Tick += Advance;
        ContentRendered += (_, _) => { _elapsed.Restart(); _timer.Start(); };
        SystemParameters.StaticPropertyChanged += OnDesktopChanged;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= OnDesktopChanged;
            _timer.Stop();
        };
    }

    private void PlaceAboveClock()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(420, area.Width);
        Height = Math.Min(124, area.Height);
        Left = Math.Max(area.Left, area.Right - Width - 8);
        Top = Math.Max(area.Top, area.Bottom - Height - 8);
    }

    private void OnDesktopChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.InvokeAsync(PlaceAboveClock);
    }

    private void Advance(object? sender, EventArgs e)
    {
        var seconds = _elapsed.Elapsed.TotalSeconds;
        _elapsed.Restart();
        if (_offset >= Track.ScrollableWidth)
        {
            _secondsAtEnd += seconds;
            if (_secondsAtEnd >= 1) Close();
            return;
        }
        _offset = Math.Min(Track.ScrollableWidth, _offset + seconds * _session.TickerSpeed);
        Track.ScrollToHorizontalOffset(_offset);
    }

    public bool IsPaused => !_timer.IsEnabled;

    private void OnPause(object sender, RoutedEventArgs e) => TogglePause();

    public void TogglePause()
    {
        if (_timer.IsEnabled)
        {
            _timer.Stop();
            PauseButton.Content = "Продолжить";
        }
        else
        {
            _elapsed.Restart();
            _timer.Start();
            PauseButton.Content = "Пауза";
        }
    }

    private void OnFaster(object sender, RoutedEventArgs e) => _session.TickerSpeed += 6;
    private void OnSlower(object sender, RoutedEventArgs e) => _session.TickerSpeed -= 6;
}
