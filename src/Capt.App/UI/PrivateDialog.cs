using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

// Native message boxes do not inherit their owner's display affinity.
internal static class PrivateDialog
{
    internal static bool ConfirmFallback(Window? owner, FallbackOffer offer)
    {
        if (WindowPrivacy.Current.Hidden) return false;
        return WindowPrivacy.Current.ShowDialog(CreateFallbackDialog(owner, offer)) && !WindowPrivacy.Current.Hidden;
    }

    internal static Window CreateFallbackDialog(Window? owner, FallbackOffer offer)
    {
        var cost = offer.MaySplit
            ? "Длинный текст может потребовать нескольких платных запросов. У каждой модели свои промежуточные заметки."
            : "Повторный запрос может быть платным.";
        var message = $"""
            Повторить исходный запрос через {offer.Provider}?

            Исходная модель · {offer.OriginalModel}
            Запасная модель · {offer.Model}

            Снимков — {offer.Images}, фрагментов текста — {offer.Texts}.
            Вопрос и инструкция останутся прежними. Новые вложения останутся в буфере.

            {cost}
            Основная модель в настройках не изменится.
            """;
        return Create(owner, "Capt · Запасная модель", message, "Отправить повторно");
    }

    /// <summary>Without an owner, as for a global shortcut, the dialog stays on top in the middle of the screen.</summary>
    public static bool Confirm(Window? owner, string title, string message, string accept) =>
        WindowPrivacy.Current.ShowDialog(Create(owner, title, message, accept));

    internal static Window Create(Window? owner, string title, string message, string accept)
    {
        var panel = new StackPanel();
        var dialog = new Window
        {
            Owner = owner, Title = title, ShowInTaskbar = false, Content = panel,
            Width = 450, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Topmost = owner is null
        };
        dialog.SetResourceReference(FrameworkElement.StyleProperty, "CaptWindow");
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = SystemParameters.WorkArea.Height * 0.6,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = Body(message)
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancel = new Button { Content = "Отмена", IsCancel = true, IsDefault = true, MinWidth = 100 };
        var confirm = new Button { Content = accept, Margin = new Thickness(8, 0, 0, 0), MinWidth = 100 };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        var footer = new Border { Child = buttons };
        footer.SetResourceReference(FrameworkElement.StyleProperty, "DialogFooter");
        panel.Children.Add(footer);
        return dialog;
    }

    // The question stands out when details follow it after an empty line.
    private static TextBlock Body(string message)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 18, 20, 20), LineHeight = 19 };
        var split = message.ReplaceLineEndings("\n").IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0)
        {
            text.Text = message;
            return text;
        }
        message = message.ReplaceLineEndings("\n");
        text.Inlines.Add(new Run(message[..split]) { FontSize = 15, FontWeight = FontWeights.SemiBold });
        text.Inlines.Add(new Run(message[split..]));
        return text;
    }
}
