using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Capt.Core;

namespace Capt.App.UI;

internal partial class ShortcutGuideWindow : CaptWindow
{
    private readonly ISettingsStore _settings;

    private string Label(CaptAction action) => _settings.Current.Shortcuts.Label(action) ?? "Нет сочетания";
    private string KeyFor(StealthKey key) =>
        _settings.Current.Shortcuts.Active(ShortcutCommand.For(key))?.ToString() ?? "Нет сочетания";

    internal void RefreshShortcuts() => Render(StealthTab.IsChecked == true);

    public ShortcutGuideWindow(ISettingsStore settings)
    {
        _settings = settings;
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
        Section("Приватность", "\uE72E",
                (Label(CaptAction.HideContent), "Сразу скрыть все окна и строки Capt. Запись продолжится. " +
                 "Чтобы вернуть текст, выберите «Возобновить показ» в трее."),
                (Label(CaptAction.ToggleStealth), stealth ? "Выключить Stealth Mode и открыть окно Capt."
                    : "Включить Stealth Mode или проверить профиль перед входом."));
        Section("Съёмка", "\uE722",
                (Label(CaptAction.CaptureRegion), "Выделить область мышью."),
                (Label(CaptAction.RepeatRegion), "Снять ту же область ещё раз без выделения."),
                (Label(CaptAction.CaptureScreen), "Снять основной экран."),
                (Label(CaptAction.Send), "Отправить выбранный снимок с вопросом. В Stealth Mode доступно для снимков из буфера."),
                ("Esc", "Отменить выделение. Также работает правая кнопка мыши."));
        Note("Если заняты стандартные клавиши снимков, Capt пробует свободные Ctrl+Alt+E и Ctrl+Alt+D. " +
             "Действующие сочетания указаны в меню значка Capt в трее.");

        Section("Запись звука", "\uE720",
                (Label(CaptAction.ToggleRecording), "Начать или остановить запись приложения из профиля. " +
                 "Если источник не найден или совпадений несколько, выберите процесс. Уточнение текста не прерывается."),
                (Label(CaptAction.SendTranscript), "Собрать снимки и тексты из буфера. Во время записи добавить новые фразы до нажатия. " +
                 (stealth ? "Для запроса с речью используется провайдер текста из профиля." : "Следующие снимки попадут в новый запрос.")));
        if (stealth)
            Section("Расшифровка и ответы", "\uE8BD",
                    (Label(CaptAction.ToggleLiveTranscript), "Показать или скрыть готовые фразы. Запись продолжается, место вывода в профиле не меняется."),
                    (Label(CaptAction.ToggleAnswer), "Показать ответ ИИ там, где его выводит профиль, или скрыть его."),
                    ($"{Label(CaptAction.PreviousAnswer)} / {Label(CaptAction.NextAnswer)}",
                     "Предыдущий / следующий из последних девяти ответов. Ничего не отправляется повторно."),
                    (Label(CaptAction.PickOutput), "Выбрать место вывода расшифровки и ответа для профиля."));
        else
            Section("Ответ ИИ", "\uE8BD",
                    (Label(CaptAction.ToggleAnswer), "Показать или скрыть окно ответа."),
                    (Label(CaptAction.ToggleTicker), "Запустить бегущую строку с ответом или поставить её на паузу."),
                    ($"{Label(CaptAction.SlowerTicker)} / {Label(CaptAction.FasterTicker)}", "Замедлить / ускорить бегущую строку."));

        Section("Буфер и запросы", "\uE77F",
                (Label(CaptAction.TypeQuestion), "Набрать вопрос поверх активной программы. Повторное нажатие отправляет его вместе с буфером, Esc отменяет."),
                (Label(CaptAction.VoiceQuestion), "Спросить голосом. Удерживайте, пока говорите. Речь распознаётся на компьютере, отправляется только текст."),
                (Label(CaptAction.SendRecent), "Отправить последние минуты записи вместе с буфером и набранным вопросом. Метка отправки не сдвигается."),
                (Label(CaptAction.AttachClipboardText), "Добавить текст из буфера обмена Windows к вложениям профиля без отправки."),
                (Label(CaptAction.TakeSelectedText), "Взять текст, выделенный в активной программе. По умолчанию он попадает в буфер Capt, " +
                 "в профиле можно включить отправку сразу. Буфер обмена Windows не меняется."),
                (Label(CaptAction.RemoveLastAttachment), "Убрать из буфера последний снимок или текст, ещё не назначенный запросу."),
                (Label(CaptAction.ClearBuffer), "Очистить буфер активного профиля после подтверждения. WAV, TXT, история и назначенные запросы сохранятся."),
                (Label(CaptAction.CancelRequest), "Отменить текущий запрос к ИИ. Запись и следующие запросы в очереди продолжатся."),
                (Label(CaptAction.RetryRequest), "Повторить неудачный или отменённый запрос с прежними вложениями, моделью и инструкцией."),
                (Label(CaptAction.PickFollowUp), "Выбрать уточнение последнего ответа. Вопрос, вложения и ответ снова отправятся в ИИ."),
                ($"{Label(CaptAction.FollowUp1)} … {Label(CaptAction.FollowUp4)}", "Первые четыре уточнения из списка профиля без открытия списка."),
                (Label(CaptAction.ForgetDialog), "Забыть прошлые вопросы и ответы, если в профиле включена память диалога."),
                (Label(CaptAction.ResetFollowUp), "Сбросить контекст уточнений, сохранив ответ и новые вложения."),
                (Label(CaptAction.CopyAnswer), stealth ? "Скопировать показанный ответ ИИ." : "Скопировать последний ответ ИИ."));

        Section("Быстрый выбор", "\uE8FD",
                (Label(CaptAction.PickProfile), "Открыть список профилей."),
                (Label(CaptAction.PickSource), "Открыть список приложений для записи."),
                (Label(CaptAction.PickInstruction), stealth ? "Выбрать инструкцию для текста в профиле." : "Выбрать инструкцию ручного анализа."),
                ("↑ ↓ · Enter · 1–9 · Esc", "Перейти, применить, выбрать по номеру или закрыть без изменений. Во время записи профиль и источник не меняются."));
        if (stealth) Note("Всплывающие уведомления отключены. Цвета индикатора у курсора можно изменить в профиле.");
        else Note("Результат команды Capt показывает коротким уведомлением. Вид уведомлений выбирается в настройках в разделе " +
             "«Горячие клавиши». После скрытия по " + Label(CaptAction.HideContent) + " уведомления не появляются.");

        if (stealth)
        {
            Note("Автоотправка снимков включается отдельно в профиле. Количество вложений видно в трее. " +
                 "Завершить Capt можно через меню значка.", secondary: false);
            Section("Чтение ответа", "\uE736",
                    (KeyFor(StealthKey.Answer), "Нажмите для показа или скрытия. Удерживайте для временного просмотра."),
                    ($"{KeyFor(StealthKey.Next)} / {KeyFor(StealthKey.Previous)}", "Следующая / предыдущая строка или страница у курсора."),
                    ($"{KeyFor(StealthKey.Answer)} + ← ↑ / ↓ →", "Удерживая сочетание, листайте назад / вперёд. H и L работают так же."),
                    (KeyFor(StealthKey.Pin), "Закрепить строку на 20 секунд. Нажмите ещё раз, чтобы снять закрепление."),
                    (KeyFor(StealthKey.ExtendPin), "Продлить закрепление на 30 секунд."),
                    (KeyFor(StealthKey.Scroll), "Начать перелистывание. Для текста у курсора интервал задаётся в профиле, для строки он равен 2 с."));
            Section("Положение и вид строки", "\uE7C2",
                    ($"{KeyFor(StealthKey.Corner)} + стрелка", "Изменить общий угол и сбросить позиции отдельных приложений."),
                    ($"{KeyFor(StealthKey.Nudge)} + стрелка", "Сдвинуть строку на 5% по выбранной оси для текущего приложения."),
                    ($"{KeyFor(StealthKey.LessOpaque)} / {KeyFor(StealthKey.MoreOpaque)}", "Уменьшить / увеличить непрозрачность текста на 10 п. п."));
        }
        else
        {
            Section("Окна и отправка", "\uE737",
                    (Label(CaptAction.ToggleWindow), "Показать или скрыть основное окно."),
                    (Label(CaptAction.Settings), "Открыть настройки."),
                    (Label(CaptAction.SaveKey), "Сохранить ключ выбранного провайдера."),
                    (Label(CaptAction.Quit), "Завершить Capt."));
        }
    }

    private void Note(string text, bool secondary = true)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) };
        if (secondary) note.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        Sections.Children.Add(note);
    }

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
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var chip = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 7, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                MaxWidth = 188,
                Child = new TextBlock { Text = keys, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Medium }
            };
            chip.SetResourceReference(Border.BackgroundProperty, "SubtleBrush");
            var text = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 3, 0, 0) };
            Grid.SetColumn(text, 1);
            row.Children.Add(chip);
            row.Children.Add(text);
            AutomationProperties.SetName(row, $"{keys}: {description}");
            list.Children.Add(row);
        }
        var section = new Border
        {
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 18),
            Child = list
        };
        section.SetResourceReference(StyleProperty, "Card");
        Sections.Children.Add(section);
    }
}
