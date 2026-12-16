using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Capt.App.Platform;

internal static partial class DisplayAffinity
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private static bool _isEnabled;
    public static bool IsGlobalProtectionEnabled => _isEnabled;
    public static event Action? ProtectionChanged;

    static DisplayAffinity()
    {
        // Подписываемся глобально на загрузку любого WPF-окна в приложении
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnAnyWindowLoaded));
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    /// <summary>
    /// Включает или выключает защиту от захвата для всех текущих и будущих окон приложения.
    /// </summary>
    public static void SetGlobalProtection(bool enable)
    {
        var changed = _isEnabled != enable;
        _isEnabled = enable;

        if (Application.Current is { } application)
        {
            foreach (Window window in application.Windows)
                ApplyToWindow(window, enable);
        }
        if (changed) ProtectionChanged?.Invoke();
    }

    public static void ApplyToWindow(Window window, bool enable)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            TrySetProtection(hwnd, enable);
        }
    }

    public static bool TrySetProtection(IntPtr hWnd, bool enable)
    {
        if (hWnd == IntPtr.Zero) return false;

        if (Environment.OSVersion.Version.Build < 19041)
        {
            Debug.WriteLine("Capt: WDA_EXCLUDEFROMCAPTURE требует Windows 10 Build 19041+.");
            return true;
        }

        var affinity = enable ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
        var success = SetWindowDisplayAffinity(hWnd, affinity);

        if (!success)
        {
            var error = Marshal.GetLastWin32Error();
            Debug.WriteLine($"Capt: Ошибка SetWindowDisplayAffinity (Код: {error}).");
        }

        return success;
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_isEnabled && sender is Window window)
        {
            ApplyToWindow(window, true);
        }
    }
}
