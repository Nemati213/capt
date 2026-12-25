using System.Windows;
using Capt.Core;

namespace Capt.App.UI;

internal partial class SettingsWindow
{
    private void RefreshFollowUps(Guid? selected = null)
    {
        var items = _settings.Current.ActiveProfile.FollowUps;
        FollowUpList.ItemsSource = items;
        FollowUpList.SelectedItem = items.FirstOrDefault(p => p.Id == selected) ?? items.FirstOrDefault();
    }

    private void OnAddFollowUp(object sender, RoutedEventArgs e) => EditFollowUp(new SystemPrompt());

    private void OnEditFollowUp(object sender, RoutedEventArgs e)
    {
        if (FollowUpList.SelectedItem is SystemPrompt command) EditFollowUp(command.Copy());
    }

    private void EditFollowUp(SystemPrompt command)
    {
        var profile = _settings.Current.ActiveProfile;
        var editor = new PromptEditorWindow(command) { Owner = this, Title = "Команда уточнения" };
        System.Windows.Automation.AutomationProperties.SetName(editor.TextBox, "Инструкция для уточнения");
        if (!Platform.WindowPrivacy.Current.ShowDialog(editor) || profile != _settings.Current.ActiveProfile) return;
        command.Name = command.Name.Trim();
        command.Text = command.Text.Trim();
        var items = profile.FollowUps.ToList();
        var index = items.FindIndex(p => p.Id == command.Id);
        if (index >= 0) items[index] = command;
        else items.Add(command);
        _session.SetFollowUps(items);
        RefreshFollowUps(command.Id);
    }

    private void OnRemoveFollowUp(object sender, RoutedEventArgs e)
    {
        var profile = _settings.Current.ActiveProfile;
        if (FollowUpList.SelectedItem is not SystemPrompt command ||
            !PrivateDialog.Confirm(this, "Команды уточнения", $"Удалить команду «{command.Name}»?", "Удалить") ||
            profile != _settings.Current.ActiveProfile) return;
        _session.SetFollowUps(profile.FollowUps.Where(p => p.Id != command.Id));
        RefreshFollowUps();
    }

    private void OnRestoreFollowUps(object sender, RoutedEventArgs e)
    {
        var profile = _settings.Current.ActiveProfile;
        if (!PrivateDialog.Confirm(this, "Команды уточнения",
            "Заменить команды этого профиля восемью стандартными командами? Ваши изменения будут потеряны.",
            "Восстановить") || profile != _settings.Current.ActiveProfile) return;
        _session.SetFollowUps(StealthProfile.DefaultFollowUps());
        RefreshFollowUps();
    }
}
