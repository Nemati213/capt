using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using Capt.Core;

namespace Capt.App.UI;

internal sealed class CursorEditor : StackPanel
{
    private readonly CheckBox _enabled = new() { Content = "Показывать индикатор у курсора" };
    private readonly UniformGrid _fields = new() { Columns = 3 };
    private readonly Canvas _preview = new() { Height = 144, Width = 160, Background = Brushes.DimGray };
    private readonly Ellipse _dot = new() { Stroke = Brushes.Black, StrokeThickness = 0.65 };
    private readonly List<Action<CursorSettings>> _load = [];
    private ISettingsStore? _store;
    private Func<CursorSettings, SignalColor> _sample = s => s.Waiting;

    internal static Brush BrushFor(SignalColor color) => color switch
    {
        SignalColor.Green => Brushes.LimeGreen, SignalColor.Red => Brushes.Tomato,
        SignalColor.Blue => Brushes.DeepSkyBlue, SignalColor.White => Brushes.White,
        SignalColor.Mint => Brushes.Aquamarine, SignalColor.Pink => Brushes.HotPink,
        SignalColor.Orange => Brushes.Orange, _ => Brushes.Gold
    };

    internal Expander Options { get; } = new()
    {
        Header = "Цвета, размер и время показа", Margin = new Thickness(0, 6, 0, 0)
    };

    public CursorEditor()
    {
        _enabled.SetResourceReference(StyleProperty, "SettingSwitch");
        Children.Add(_enabled);
        _enabled.Click += (_, _) =>
        {
            _store?.Update(s => s.ActiveProfile.Cursor.Enabled = _enabled.IsChecked == true);
            Preview();
        };
        Children.Add(Options);
        var panel = new WrapPanel();
        panel.Children.Add(_preview);
        _preview.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M80,72 L80,90 85,85 89,93 92,91 88,83 95,83 Z"),
            Fill = Brushes.White, Stroke = Brushes.Black
        });
        _preview.Children.Add(_dot);
        _preview.ClipToBounds = true;
        var geometry = new WrapPanel { Width = 206, Margin = new Thickness(8, 0, 0, 0) };
        panel.Children.Add(geometry);
        Number(geometry, "Размер", 4, 20, s => s.Size, (s, n) => s.Size = n);
        Number(geometry, "Видимость, %", 10, 100, s => s.Opacity * 10, (s, n) => s.Opacity = n / 10, 10);
        Number(geometry, "Сдвиг по X", -60, 60, s => s.OffsetX, (s, n) => s.OffsetX = n);
        Number(geometry, "Сдвиг по Y", -60, 60, s => s.OffsetY, (s, n) => s.OffsetY = n);
        ColorField("Ожидание", s => s.Waiting, (s, c) => s.Waiting = c);
        ColorField("Готово", s => s.Ready, (s, c) => s.Ready = c);
        ColorField("Ошибка", s => s.Error, (s, c) => s.Error = c);
        ColorField("Старт записи", s => s.Recording, (s, c) => s.Recording = c);
        ColorField("Снимок и стоп", s => s.Brief, (s, c) => s.Brief = c);
        var content = new StackPanel();
        content.Children.Add(panel);
        content.Children.Add(_fields);
        var times = new UniformGrid { Columns = 4 };
        content.Children.Add(times);
        Number(times, "Готово, с", 1, 10, s => s.ReadySeconds, (s, n) => s.ReadySeconds = n);
        Number(times, "Ошибка, с", 1, 10, s => s.ErrorSeconds, (s, n) => s.ErrorSeconds = n);
        Number(times, "Запись, с", 1, 10, s => s.RecordingSeconds, (s, n) => s.RecordingSeconds = n);
        Number(times, "Снимок, мс", 100, 3000, s => s.SnapshotMilliseconds, (s, n) => s.SnapshotMilliseconds = n, 100);
        Options.Content = content;
    }

    private static ComboBox Field(Panel parent, string label)
    {
        var group = new StackPanel { Margin = new Thickness(0, 6, 6, 4) };
        if (parent is WrapPanel) group.Width = 96;
        group.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) });
        var picker = new ComboBox();
        AutomationProperties.SetName(picker, label);
        group.Children.Add(picker);
        parent.Children.Add(group);
        return picker;
    }

    private void Number(Panel parent, string label, int min, int max, Func<CursorSettings, int> read,
                        Action<CursorSettings, int> save, int step = 1)
    {
        var picker = Field(parent, label);
        picker.ItemsSource = Enumerable.Range(0, (max - min) / step + 1).Select(i => min + i * step);
        _load.Add(s => picker.SelectedItem = read(s));
        picker.SelectionChanged += (_, _) =>
        {
            if (_store is null || picker.SelectedItem is not int n) return;
            _store.Update(s => save(s.ActiveProfile.Cursor, n));
            Preview();
        };
    }

    private void ColorField(string label, Func<CursorSettings, SignalColor> read, Action<CursorSettings, SignalColor> save)
    {
        var picker = Field(_fields, label);
        string[] names = ["Жёлтый", "Зелёный", "Красный", "Голубой", "Белый", "Мятный", "Розовый", "Оранжевый"];
        foreach (var color in Enum.GetValues<SignalColor>())
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Ellipse { Width = 11, Height = 11, Fill = BrushFor(color), Stroke = Brushes.Gray });
            row.Children.Add(new TextBlock { Margin = new Thickness(6, 0, 0, 0), Text = names[(int)color] });
            picker.Items.Add(new ComboBoxItem { Content = row, Tag = color });
        }
        _load.Add(s => picker.SelectedIndex = (int)read(s));
        picker.SelectionChanged += (_, _) =>
        {
            if (_store is null || picker.SelectedItem is not ComboBoxItem { Tag: SignalColor color }) return;
            _store.Update(s => save(s.ActiveProfile.Cursor, color));
            _sample = read;
            Preview();
        };
    }

    public void LoadProfile(ISettingsStore store)
    {
        _store = null;
        var style = store.Current.ActiveProfile.Cursor;
        _enabled.IsChecked = style.Enabled;
        foreach (var load in _load) load(style);
        _store = store;
        Preview();
    }

    private void Preview()
    {
        if (_store is null) return;
        var style = _store.Current.ActiveProfile.Cursor;
        _dot.Width = _dot.Height = style.Size;
        _dot.Fill = BrushFor(_sample(style));
        _dot.Opacity = style.Enabled ? style.Opacity / 10d : 0;
        Canvas.SetLeft(_dot, 80 + style.OffsetX);
        Canvas.SetTop(_dot, Math.Min(_preview.Height - style.Size, 72 + style.OffsetY));
    }
}
