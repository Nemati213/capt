using System.Windows;
using System.Windows.Controls;
using Capt.App.Platform;

namespace Capt.App.UI;

// Native message boxes do not inherit their owner's display affinity.
internal static class PrivateDialog
{
    public static bool Confirm(Window owner, string title, string message, string accept)
    {
        var panel = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Owner = owner, Title = title, ShowInTaskbar = false, Content = panel,
            Width = 430, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = SystemParameters.WorkArea.Height * 0.6,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var cancel = new Button { Content = "Отмена", IsCancel = true, IsDefault = true, MinWidth = 90 };
        var confirm = new Button { Content = accept, Margin = new Thickness(8, 0, 0, 0), MinWidth = 90 };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        return WindowPrivacy.Current.ShowDialog(dialog);
    }
}
