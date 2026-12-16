using System.Windows;
using System.Windows.Controls;
using Capt.Core;

namespace Capt.App.UI;

internal partial class PromptEditorWindow : Window
{
    public PromptEditorWindow(SystemPrompt prompt)
    {
        Prompt = prompt;
        InitializeComponent();
        NameBox.Text = prompt.Name;
        TextBox.Text = prompt.Text;
        Loaded += (_, _) => NameBox.Focus();
        Refresh();
    }

    public SystemPrompt Prompt { get; }

    private void OnChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (SaveButton is null) return;
        SaveButton.IsEnabled = NameBox.Text.Trim().Length > 0 && TextBox.Text.Trim().Length > 0;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        Prompt.Name = NameBox.Text;
        Prompt.Text = TextBox.Text;
        DialogResult = true;
    }
}
