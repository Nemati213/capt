using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Capt.Core;

namespace Capt.App.UI;

internal partial class TextStyleEditor : UserControl
{
    private ISettingsStore? _store;
    private TextOutputSettings? _output;
    private bool _reading;
    private bool Taskbar => _output?.Destination == TextDestination.Taskbar;

    public TextStyleEditor()
    {
        InitializeComponent();
        Tint.ItemsSource = new Dictionary<TextTint, string>
        {
            [TextTint.Automatic] = "Авто", [TextTint.White] = "Белый", [TextTint.Mint] = "Мятный",
            [TextTint.Amber] = "Янтарный", [TextTint.Sky] = "Голубой", [TextTint.Rose] = "Розовый"
        };
        SizePicker.ItemsSource = Enumerable.Range(10, 9);
        Position.ItemsSource = new Dictionary<AnswerCorner, string>
        {
            [AnswerCorner.TopLeft] = "Слева вверху", [AnswerCorner.TopRight] = "Справа вверху",
            [AnswerCorner.BottomLeft] = "Слева внизу", [AnswerCorner.BottomRight] = "Справа внизу"
        };
    }

    public void LoadOutput(ISettingsStore store, TextOutputSettings output, string sample)
    {
        _reading = true;
        _store = store;
        _output = output;
        Tint.SelectedValue = output.Tint;
        SizePicker.SelectedItem = output.Size(Taskbar ? 12 : output.Destination == TextDestination.Window ? 14 : 13);
        Alpha.Value = output.Alpha(Taskbar) * 10;
        Position.IsEnabled = !Taskbar;
        Position.SelectedValue = Taskbar ? AnswerCorner.BottomRight : output.Placement();
        Position.ToolTip = Taskbar ? "Положение зависит от панели задач Windows" : null;
        Sample.Text = sample;
        _reading = false;
        Preview();
    }

    private void Edit(object sender, RoutedEventArgs e)
    {
        if (_reading || _store is null || _output is null) return;
        _store.Update(_ =>
        {
            if (sender == Tint) _output.Tint = (TextTint)Tint.SelectedValue;
            if (sender == SizePicker) _output.FontSize = (int)SizePicker.SelectedItem;
            if (sender == Alpha)
            {
                if (Taskbar) _output.StatusItemOpacityStep = (int)Alpha.Value;
                else _output.TextOpacity = (int)Alpha.Value;
            }
            if (sender == Position)
            {
                _output.Corner = Position.SelectedValue.ToString();
                _output.AppPositions.Clear();
            }
        });
        Preview();
    }

    private void Preview()
    {
        var corner = (AnswerCorner)Position.SelectedValue;
        Sample.HorizontalAlignment = corner is AnswerCorner.TopLeft or AnswerCorner.BottomLeft
            ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Sample.VerticalAlignment = corner is AnswerCorner.TopLeft or AnswerCorner.TopRight
            ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Sample.FontSize = (int)SizePicker.SelectedItem;
        Sample.Foreground = OutputStyle.BrushFor((TextTint)Tint.SelectedValue, Brushes.White);
        Sample.Opacity = Alpha.Value / 10;
        Percent.Text = Sample.Opacity.ToString("P0");
    }
}

internal static class OutputStyle
{
    public static Brush BrushFor(TextTint tint, Brush fallback) => tint switch
    {
        TextTint.White => Brushes.White, TextTint.Mint => Brushes.Aquamarine,
        TextTint.Amber => Brushes.Gold, TextTint.Sky => Brushes.LightSkyBlue,
        TextTint.Rose => Brushes.LightPink, _ => fallback
    };
}
