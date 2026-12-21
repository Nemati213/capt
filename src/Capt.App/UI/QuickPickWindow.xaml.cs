using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Capt.App.UI;

internal sealed record QuickPickItem(string Title, string? Detail, bool Current, Action Apply)
{
    public string Number { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string Spoken => $"{Number} {Title}{(Detail is null ? "" : ", " + Detail)}{(Current ? ", выбрано" : "")}".Trim();
}

/// <summary>What one list offers now. <paramref name="Blocked"/> keeps the list readable but unselectable.</summary>
internal sealed record QuickPickContent(string Title, string Hint, IReadOnlyList<QuickPickItem> Items, string? Blocked = null);

/// <summary>
/// A compact keyboard list for profiles, sources and instructions. Nothing changes until Enter or a digit;
/// Esc and switching to another window close it without changes.
/// </summary>
internal partial class QuickPickWindow : CaptWindow
{
    private Func<QuickPickContent>? _build;
    private QuickPickContent? _content;
    private Func<bool>? _refresh;

    public QuickPickWindow() => InitializeComponent();

    public object? Kind { get; private set; }
    public bool IsBlocked => _content?.Blocked is not null;
    public IReadOnlyList<QuickPickItem> Choices => (Items.ItemsSource as IReadOnlyList<QuickPickItem>) ?? [];
    public int Selected => Items.SelectedIndex;

    /// <param name="refresh">F5 action, such as listing audio sessions again. Returns whether it ran.</param>
    public void Open(object kind, Func<QuickPickContent> build, Func<bool>? refresh = null)
    {
        Load(kind, build, refresh);
        Present();
        if (IsVisible) Dispatcher.BeginInvoke(FocusSelection, DispatcherPriority.Input);
    }

    /// <summary>Fills the list without showing it.</summary>
    internal void Load(object kind, Func<QuickPickContent> build, Func<bool>? refresh = null)
    {
        Kind = kind;
        Items.MaxHeight = kind is Capt.Core.CaptAction.PickFollowUp
            ? Math.Clamp(SystemParameters.WorkArea.Height - 220, 150, 440) : 320;
        _build = build;
        _refresh = refresh;
        Reload(keepSelection: false);
    }

    /// <summary>Rebuilds the list, for example when a recording starts while it is open.</summary>
    public void Reload(bool keepSelection = true)
    {
        if (_build is null) return;
        var previous = keepSelection ? (Items.SelectedItem as QuickPickItem)?.Title : null;
        _content = _build();
        var blocked = _content.Blocked is not null;
        var items = _content.Items.Select((item, i) => item with
        {
            Number = i < 9 ? $"{i + 1}" : "",
            Enabled = item.Enabled && !blocked
        }).ToArray();
        Header.Text = _content.Title;
        Hint.Text = _content.Blocked ?? _content.Hint;
        Hint.SetResourceReference(TextBlock.ForegroundProperty, blocked ? "WarningBrush" : "SecondaryTextBrush");
        Keys.Text = blocked ? "Esc — закрыть"
            : "↑ ↓ — выбор · Enter — применить · 1–9 — сразу · Esc — закрыть без изменений" +
              (_refresh is null ? "" : " · F5 — обновить");
        Items.ItemsSource = items;
        var index = Array.FindIndex(items, item => item.Title == previous && item.Enabled);
        if (index < 0) index = Array.FindIndex(items, item => item.Current && item.Enabled);
        if (index < 0) index = Array.FindIndex(items, item => item.Enabled);
        Items.SelectedIndex = index;
        if (index >= 0) Items.ScrollIntoView(items[index]);
    }

    private void FocusSelection()
    {
        if (Items.SelectedIndex >= 0 &&
            Items.ItemContainerGenerator.ContainerFromIndex(Items.SelectedIndex) is ListBoxItem item) item.Focus();
        else Items.Focus();
    }

    private void Move(int step) => MoveFrom(Items.SelectedIndex, step);

    private void MoveFrom(int start, int step)
    {
        var items = Choices;
        for (var i = start + step; i >= 0 && i < items.Count; i += step)
        {
            if (!items[i].Enabled) continue;
            Items.SelectedIndex = i;
            Items.ScrollIntoView(items[i]);
            FocusSelection();
            return;
        }
    }

    /// <summary>Applies the item if the list still allows changes. Returns whether it was applied.</summary>
    public bool Choose(int index)
    {
        var items = Choices;
        if (_build is null || index < 0 || index >= items.Count || !items[index].Enabled) return false;
        // The state may have changed since the list opened, for example by a recording started from the tray.
        if (_build().Blocked is not null)
        {
            Reload();
            return false;
        }
        Hide();
        items[index].Apply();
        return true;
    }

    internal void OnKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        switch (key)
        {
            case Key.Escape: Hide(); break;
            case Key.Enter: Choose(Items.SelectedIndex); break;
            case Key.Up: Move(-1); break;
            case Key.Down: Move(1); break;
            case Key.Home: MoveFrom(-1, 1); break;
            case Key.End: MoveFrom(Choices.Count, -1); break;
            case Key.F5 when _refresh?.Invoke() == true: Reload(); break;
            case >= Key.D1 and <= Key.D9: Choose(key - Key.D1); break;
            case >= Key.NumPad1 and <= Key.NumPad9: Choose(key - Key.NumPad1); break;
            default: e.Handled = false; break;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => Choose(Items.SelectedIndex);

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible) Hide();
    }
}
