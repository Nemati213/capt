using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Capt.Core;

namespace Capt.App.UI;

internal partial class TextStyleEditor : UserControl
{
    private ISettingsStore? _store;
    private TextOutputSettings? _output;
    private readonly Dictionary<TextTint, string> _tints;
    private bool _reading;
    private bool CursorCard => _output?.Destination == TextDestination.CursorCard;

    public TextStyleEditor()
    {
        InitializeComponent();
        _tints = new Dictionary<TextTint, string>
        {
            [TextTint.Automatic] = "Авто", [TextTint.White] = "Белый", [TextTint.Mint] = "Мятный",
            [TextTint.Amber] = "Янтарный", [TextTint.Sky] = "Голубой", [TextTint.Rose] = "Розовый"
        };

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
        Tint.ItemsSource = CursorCard ? new Dictionary<TextTint, string>(_tints)
        {
            [TextTint.Automatic] = "По умолчанию", [TextTint.Black] = "Чёрный"
        } : _tints;
        Tint.SelectedValue = output.Color();
        SizePicker.ItemsSource = Enumerable.Range(10, CursorCard ? 19 : 9);
        SizePicker.SelectedItem = output.Size(output.Destination == TextDestination.Window ? 14 : 13);
        Alpha.Value = output.Alpha() * 10;
        Position.IsEnabled = !CursorCard;
        Position.SelectedValue = CursorCard ? AnswerCorner.BottomRight : output.Placement();
        Position.Visibility = CursorCard ? Visibility.Collapsed : Visibility.Visible;
        Shadow.Visibility = LightSample.Visibility = CursorCard ? Visibility.Visible : Visibility.Collapsed;
        Shadow.IsChecked = output.CursorShadow;
        Sample.Text = sample;
        _reading = false;
        Preview();
    }

    private void Edit(object sender, RoutedEventArgs e)
    {
        if (_reading || _store is null || _output is null) return;
        _store.Update(_ =>
        {
            if (sender == Tint && Tint.SelectedValue is TextTint tint)
            {
                if (CursorCard) _output.CursorTint = tint;
                else _output.Tint = tint;
            }
            if (sender == SizePicker && SizePicker.SelectedItem is int size)
            {
                if (CursorCard) _output.CursorFontSize = size;
                else _output.FontSize = size;
            }
            if (sender == Alpha) _output.SetOpacity((int)Alpha.Value);
            if (sender == Shadow) _output.CursorShadow = Shadow.IsChecked == true;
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
        Sample.HorizontalAlignment = CursorCard || corner is AnswerCorner.TopLeft or AnswerCorner.BottomLeft
            ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Sample.VerticalAlignment = CursorCard ? VerticalAlignment.Center : corner is AnswerCorner.TopLeft or AnswerCorner.TopRight
            ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Sample.FontSize = (int)SizePicker.SelectedItem;
        var tint = _output!.Color();
        Sample.Foreground = OutputStyle.BrushFor(tint, Brushes.White);
        Sample.Effect = CursorCard && _output.CursorShadow ? OutputStyle.ShadowFor(tint) : null;
        Sample.Opacity = Alpha.Value / 10;
        Percent.Text = Sample.Opacity.ToString("P0");
    }
}

internal static class OutputStyle
{
    private static readonly DropShadowEffect DarkShadow = Shadow(Colors.Black);
    private static readonly DropShadowEffect LightShadow = Shadow(Colors.White);

    private static DropShadowEffect Shadow(Color color)
    {
        var effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 1, Color = color };
        effect.Freeze();
        return effect;
    }

    public static DropShadowEffect ShadowFor(TextTint tint) => tint == TextTint.Black ? LightShadow : DarkShadow;

    public static Brush BrushFor(TextTint tint, Brush fallback) => tint switch
    {
        TextTint.Black => Brushes.Black, TextTint.White => Brushes.White, TextTint.Mint => Brushes.Aquamarine,
        TextTint.Amber => Brushes.Gold, TextTint.Sky => Brushes.LightSkyBlue,
        TextTint.Rose => Brushes.LightPink, _ => fallback
    };
}
