using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace Capt.App.Platform;

internal static partial class DisplayAffinity
{
    private const uint ExcludeFromCapture = 0x11;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint window, uint affinity);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowDisplayAffinity(nint window, out uint affinity);

    public static string? Apply(nint window, bool enable)
    {
        if (enable && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return "Для исключения окна из захвата нужна Windows 10 версии 2004 или новее.";
        uint expected = enable ? ExcludeFromCapture : 0;
        if (!SetWindowDisplayAffinity(window, expected))
            return $"SetWindowDisplayAffinity · код {Marshal.GetLastPInvokeError()}";
        if (!GetWindowDisplayAffinity(window, out var actual))
            return $"GetWindowDisplayAffinity · код {Marshal.GetLastPInvokeError()}";
        return actual == expected ? null : $"Windows вернула режим 0x{actual:X} вместо 0x{expected:X}.";
    }
}

/// <summary>One UI-thread policy for every Capt window. A hidden session needs explicit resumption.</summary>
internal sealed class WindowPrivacy(Func<nint, bool, string?> apply)
{
    public static WindowPrivacy Current { get; } = new(DisplayAffinity.Apply);
    public bool Enabled { get; private set; }
    public bool Hidden { get; private set; }
    public string? Failure { get; private set; }
    public event Action? Changed;
    public event Action<string>? Warning;

    private static Window[] Windows => Application.Current?.Windows.Cast<Window>().ToArray() ?? [];
    private readonly HashSet<ComboBox> _openLists = [];
    // Plain Win32 windows are not in Application.Windows. Each comes with the action that takes it off the screen.
    private readonly Dictionary<nint, Action> _nativeWindows = [];

    // ComboBox lists live in separate native windows outside Application.Windows.
    public static void RegisterPopups()
    {
        // WPF can skip Loaded for a control with no instance handlers. At first layout the
        // template exists even for a list opened programmatically without focus or input.
        EventManager.RegisterClassHandler(typeof(ComboBox), FrameworkElement.SizeChangedEvent,
            new SizeChangedEventHandler((sender, _) =>
            {
                var combo = (ComboBox)sender;
                if (combo.Template?.FindName("PART_Popup", combo) is not Popup { Child: { } child }) return;
                combo.DropDownOpened -= ListOpened;
                combo.DropDownClosed -= ListClosed;
                combo.DropDownOpened += ListOpened;
                combo.DropDownClosed += ListClosed;
                PresentationSource.RemoveSourceChangedHandler(child, OnPopupSource);
                PresentationSource.AddSourceChangedHandler(child, OnPopupSource);
            }));
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler((sender, args) =>
            {
                // Dynamic tips can include source names, paths and provider errors.
                if ((Current.Enabled || Current.Hidden) && sender is FrameworkElement element &&
                    element.GetBindingExpression(FrameworkElement.ToolTipProperty) is not null)
                    args.Handled = true;
            }));
    }

    private static void ListOpened(object? sender, EventArgs args)
    {
        if (sender is ComboBox combo) Current._openLists.Add(combo);
    }

    private static void ListClosed(object? sender, EventArgs args)
    {
        if (sender is ComboBox combo) Current._openLists.Remove(combo);
    }

    private void CloseLists()
    {
        foreach (var combo in _openLists.ToArray()) combo.IsDropDownOpen = false;
        _openLists.Clear();
    }

    private static void OnPopupSource(object sender, SourceChangedEventArgs args)
    {
        if (args.NewSource is not HwndSource source || sender is not UIElement child) return;
        var error = Current.Enabled ? DisplayAffinity.Apply(source.Handle, true) : null;
        // Do not tear down the popup in the middle of WPF attaching its visual tree.
        child.SetCurrentValue(UIElement.OpacityProperty, Current.Hidden || error is not null ? 0d : 1d);
        if (error is not null)
            child.Dispatcher.BeginInvoke(() => Current.Report(error));
    }

    public void SetProtection(bool enable)
    {
        CloseLists();
        Enabled = enable;
        Failure = null;
        // A failure can close owned windows, so finish the pass before hiding anything.
        foreach (var handle in Windows.Select(window => new WindowInteropHelper(window).Handle)
                     .Concat(_nativeWindows.Keys).ToArray())
        {
            if (handle == 0) continue;
            var error = apply(handle, enable);
            Failure ??= error;
        }
        if (Failure is { } failure) Report(failure);
        Changed?.Invoke();
    }

    private void Report(string error)
    {
        Failure = error;
        if (Enabled) Hide();
        Warning?.Invoke(error);
    }

    public void Hide()
    {
        if (Hidden) return;
        Hidden = true;
        CloseLists();
        foreach (var window in Windows)
            if (window.IsVisible) window.Hide();
        foreach (var hide in _nativeWindows.Values.ToArray()) hide();
        Changed?.Invoke();
    }

    public bool Resume()
    {
        if (!Hidden) return true;
        SetProtection(Enabled);
        if (Enabled && Failure is not null) return false;
        Hidden = false;
        Changed?.Invoke();
        return !Hidden;
    }

    // EnsureHandle creates a hidden native window. Loaded is too late to protect its first frame.
    private bool Prepare(Window window) => !Hidden && Prepare(new WindowInteropHelper(window).EnsureHandle());

    private bool Prepare(nint handle)
    {
        if (Hidden) return false;
        if (Enabled && apply(handle, true) is { } error)
        {
            Report(error);
            return false;
        }
        return !Hidden;
    }

    public bool TryShow(Window window)
    {
        if (!Prepare(window)) return false;
        window.Show();
        return window.IsVisible;
    }

    /// <summary>The same check for a plain Win32 window. Call <see cref="Forget"/> before destroying it.</summary>
    /// <param name="hide">Runs when Capt hides all of its content.</param>
    public bool TryShow(nint window, Action show, Action hide)
    {
        if (!Prepare(window)) return false;
        _nativeWindows[window] = hide;
        show();
        return !Hidden;
    }

    public void Forget(nint window) => _nativeWindows.Remove(window);

    public bool ShowDialog(Window window)
    {
        try { return Prepare(window) && window.ShowDialog() == true; }
        finally
        {
            // Hiding a modal editor ends its nested message loop without closing the HWND.
            if (Windows.Contains(window)) window.Close();
        }
    }
}
