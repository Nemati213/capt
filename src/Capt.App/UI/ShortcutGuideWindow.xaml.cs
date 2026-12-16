using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Capt.Core;

namespace Capt.App.UI;

internal partial class ShortcutGuideWindow : CaptWindow
{
    private const string P = CaptActions.Prefix;

    public ShortcutGuideWindow(ISettingsStore settings)
    {
        InitializeComponent();
        WindowPlacement.Attach(this, "CaptShortcutGuide", settings);
        Render(stealth: false);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (Sections is not null) Render(StealthTab.IsChecked == true);
    }

    private void Render(bool stealth)
    {
        Sections.Children.Clear();
        Section("Съёмка", "",
                (CaptAction.CaptureRegion.Shortcut(), "Выделить область мышью."),
                (CaptAction.CaptureScreen.Shortcut(), "Снять основной экран."),
                ("Esc", "Отменить выделение. Также работает правая кнопка мыши."));
        Note($"Если R или S заняты, Capt пробует {P}E или {P}D соответственно. " +
             "Действующие сочетания указаны в меню значка Capt в трее.");

        Section("Запись звука", "",
                (CaptAction.ToggleRecording.Shortcut(), "Начать или остановить запись приложения из профиля. " +
                 "Если источник не найден или совпадений несколько, выберите процесс. Уточнение текста не прерывается."));

        if (stealth)
        {
            Section("Расшифровка", "",
                    (CaptAction.SendTranscript.Shortcut(), "Отправить готовые фразы текущей записи по настройкам профиля. " +
                     "Запись продолжится. Окно расшифровки доступно из трея."));
            Note("После съёмки Capt сразу отправляет снимок выбранному провайдеру. Статус виден в значке Capt в трее. " +
                 "Выключить Stealth Mode и завершить Capt можно через меню значка.", secondary: false);
            Section("Чтение ответа", "",
                    ($"{P}A", "Удерживайте, чтобы видеть строку ответа."),
                    ($"{P}J / {P}K", "Следующая / предыдущая строка при показе или закреплении."),
                    ($"{P}A + ← ↑ / ↓ →", "Удерживая сочетание, листайте назад / вперёд. H и L работают так же."),
                    ($"{P}P", "Закрепить строку на 20 секунд. Нажмите ещё раз, чтобы снять закрепление."),
                    ($"{P};", "Продлить закрепление на 30 секунд."),
                    ($"{P}L", "При закреплении начать перелистывание с шагом в две секунды."));
            Section("Положение и вид строки", "",
                    ($"{P}Z + стрелка", "Изменить общий угол и сбросить позиции отдельных приложений."),
                    ($"{P}X + стрелка", "Сдвинуть строку на 5% по выбранной оси для текущего приложения."),
                    ($"{P}[ / {P}]", "Уменьшить / увеличить непрозрачность текста на 10 п. п."));
            Section("Кнопка Capt на панели задач", "",
                    ($"{P}M", "Запустить или остановить бегущую строку с ответом."),
                    ($"{P}, / {P}.", "Уменьшить / увеличить непрозрачность значка, статуса и бегущей строки."),
                    ($"{P}- / {P}=", "Сузить / расширить кнопку на 10 единиц."),
                    ($"{P}9 / {P}0", "Замедлить / ускорить бегущую строку."));
        }
        else
        {
            Section("Окна и отправка", "",
                    (CaptAction.ToggleWindow.Shortcut(), "Показать или скрыть основное окно."),
                    (CaptAction.Send.Shortcut(), "Отправить готовый снимок с текущим вопросом выбранному провайдеру."),
                    (CaptAction.SendTranscript.Shortcut(), "Отправить текст из вкладки «Расшифровка». Для старой записи используйте кнопку «Отправить в ИИ» в истории."),
                    (CaptAction.Settings.Shortcut(), "Открыть настройки."),
                    (CaptAction.SaveKey.Shortcut(), "Сохранить ключ выбранного провайдера."),
                    (CaptAction.ToggleStealth.Shortcut(), "Включить Stealth Mode или проверить профиль перед входом."),
                    (CaptAction.Quit.Shortcut(), "Завершить Capt."));
        }
    }

    private void Note(string text, bool secondary = true) => Sections.Children.Add(new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 18),
        Foreground = secondary ? (Brush)FindResource("SecondaryTextBrush") : Brushes.Black
    });

    private void Section(string title, string glyph, params (string Keys, string Description)[] rows)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph") });
        var titleText = new TextBlock { Text = title, Style = (Style)FindResource("Header") };
        AutomationProperties.SetHeadingLevel(titleText, AutomationHeadingLevel.Level2);
        header.Children.Add(titleText);
        Sections.Children.Add(header);

        var list = new StackPanel();
        foreach (var (keys, description) in rows)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var chip = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 7, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = keys, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Medium }
            };
            var text = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 3, 0, 0) };
            Grid.SetColumn(text, 1);
            row.Children.Add(chip);
            row.Children.Add(text);
            AutomationProperties.SetName(row, $"{keys}: {description}");
            list.Children.Add(row);
        }
        Sections.Children.Add(new Border
        {
            Background = (Brush)FindResource("PanelBrush"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 18),
            Child = list
        });
    }
}
