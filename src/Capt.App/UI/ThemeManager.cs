using System.ComponentModel;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using Capt.App.Platform;
using Capt.Core;
using Microsoft.Win32;

namespace Capt.App.UI;

/// <summary>One application palette, independent of recording and output profiles.</summary>
internal sealed class ThemeManager : IDisposable
{
    private readonly Application _app = Application.Current;
    private readonly AppSettings _settings;
    private readonly Func<bool> _windowsDark;
    private readonly Func<bool> _highContrast;
    private readonly Func<bool> _transparency;
    private ResourceDictionary? _palette;
    private bool _disposed;

    internal ThemeManager(AppSettings settings, Func<bool>? windowsDark = null, Func<bool>? highContrast = null,
        Func<bool>? transparency = null)
    {
        _settings = settings;
        _windowsDark = windowsDark ?? (() => Personalization("AppsUseLightTheme") is 0);
        _highContrast = highContrast ?? (() => SystemParameters.HighContrast);
        _transparency = transparency ?? (() => Personalization("EnableTransparency") is 1);
        Refresh();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
    }

    private static int? Personalization(string name)
    {
        try
        {
            // App colors are independent of the taskbar's SystemUsesLightTheme.
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue(name) as int?;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) => QueueRefresh();

    private void OnSystemParameterChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast)) QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (!_app.Dispatcher.HasShutdownStarted) _app.Dispatcher.BeginInvoke(Refresh);
    }

    internal void Refresh()
    {
        if (_disposed) return;
        var dark = _settings.Theme == AppTheme.Dark || (_settings.Theme == AppTheme.System && _windowsDark());
        var name = _highContrast() ? "HighContrast" : dark ? "Dark" : "Light";
        var uri = new Uri($"pack://application:,,,/Capt;component/Themes/{name}.xaml");
        var mica = name != "HighContrast" && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && _transparency();
        if (_palette?.Source == uri)
        {
            // Windows can change transparency independently of its app color mode.
            if (!Equals(_palette["UseMica"], mica)) _palette["UseMica"] = mica;
            return;
        }

        var resources = _app.Resources.MergedDictionaries;
        var next = new ResourceDictionary { Source = uri };
        next["DarkCaption"] = name == "Dark";
        next["UseMica"] = mica;
        if (_palette is null) resources.Add(next);
        else resources[resources.IndexOf(_palette)] = next;
        _palette = next;
    }

    public static readonly DependencyProperty DarkCaptionProperty = DependencyProperty.RegisterAttached(
        "DarkCaption", typeof(bool), typeof(ThemeManager), new PropertyMetadata(false, OnCaptionChanged));

    public static bool GetDarkCaption(Window window) => (bool)window.GetValue(DarkCaptionProperty);
    public static void SetDarkCaption(Window window, bool dark) => window.SetValue(DarkCaptionProperty, dark);

    private static void OnCaptionChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var window = (Window)target;
        window.SourceInitialized -= SetCaption;
        // Never create a native window just to change its colors.
        if (new WindowInteropHelper(window).Handle == IntPtr.Zero) window.SourceInitialized += SetCaption;
        else SetCaption(window, EventArgs.Empty);
    }

    private static void SetCaption(object? sender, EventArgs args)
    {
        var window = (Window)sender!;
        window.SourceInitialized -= SetCaption;
        var dark = GetDarkCaption(window) ? 1 : 0;
        // Unsupported DWM versions retain the system caption.
        Native.DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, Native.DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        if (_palette is not null) _app.Resources.MergedDictionaries.Remove(_palette);
    }
}
