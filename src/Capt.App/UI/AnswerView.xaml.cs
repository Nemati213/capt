using System.Windows;
using System.Windows.Controls;
using Capt.Core;


namespace Capt.App.UI;

internal partial class AnswerView : UserControl
{
    internal TickerPresenter Ticker { private get; set; } = null!;
    internal ICaptCommands? Commands { private get; set; }
    private int _bookmark;
    internal LineReaderWindow? Reader { get; private set; }

    public AnswerView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Reader?.Close(); };
    }

    /// <summary>Card inside the workspace: more room below the text, and a way to open the separate window.</summary>
    internal void Embed()
    {
        OpenButton.Visibility = Visibility.Visible;
        Heading.Children.Remove(FollowUpButton);
        Heading.Margin = new Thickness(0, 0, 0, 10);
        FollowUpButton.Margin = new Thickness(0, 4, 4, 0);
        Actions.Children.Insert(0, FollowUpButton);
        Actions.Margin = new Thickness(0, 6, 0, 0);
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        // A growing answer keeps the reader's scroll position. A new answer starts from the top.
        if (DataContext is CaptureSession { StreamingAnswer: not null } && Body.Text.Length > 0) return;
        ((TextBox)sender).ScrollToHome();
        Reader?.Close();
        _bookmark = 0;
    }

    private void OnHint(object sender, RoutedEventArgs e)
    {
        if (Reader is { } current) { current.Activate(); return; }
        if (Body.LineCount < 1) return;
        var reader = new LineReaderWindow(Body, _bookmark) { Owner = Window.GetWindow(this) };
        Reader = reader;
        reader.Closed += (_, _) =>
        {
            _bookmark = reader.CharacterIndex;
            Reader = null;
        };
        if (!Platform.WindowPrivacy.Current.TryShow(reader)) reader.Close();
    }

    private void OnFollowUp(object sender, RoutedEventArgs e) => Commands?.Perform(CaptAction.PickFollowUp);

    private void OnCopy(object sender, RoutedEventArgs e) => Commands?.Perform(CaptAction.CopyAnswer);

    private void OnOpen(object sender, RoutedEventArgs e) => Commands?.ShowAnswerWindow();

    private void OnTicker(object sender, RoutedEventArgs e) => Ticker.Open();

    private void OnCancelWaiting(object sender, RoutedEventArgs e) =>
        ((CaptureSession)DataContext).CancelWaiting();

    private void OnCancelAnalysis(object sender, RoutedEventArgs e) =>
        ((CaptureSession)DataContext).CancelAnalysis();

    private async void OnFallback(object sender, RoutedEventArgs e) =>
        await ((CaptureSession)DataContext).RetryWithFallbackAsync(
            offer => PrivateDialog.ConfirmFallback(Window.GetWindow(this), offer));

    private async void OnRetryAnalysis(object sender, RoutedEventArgs e) =>
        await ((CaptureSession)DataContext).RetryAnalysisAsync();
}
