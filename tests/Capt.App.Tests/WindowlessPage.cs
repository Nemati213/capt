using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// Lays out a window's content in memory. No native window is created, so tests built on this never reach
/// the desktop, the taskbar or the focus and can run while someone works on the computer.
/// </summary>
internal static class WindowlessPage
{
    internal static Border Detach(Window window, CaptureSession? session = null, string background = "PanelBrush")
    {
        var content = (UIElement)window.Content;
        window.Content = null;
        var page = new Border { DataContext = session, UseLayoutRounding = true };
        VisualTreeHelper.SetRootDpi(page, new DpiScale(1, 1));
        NameScope.SetNameScope(page, NameScope.GetNameScope(window)); // Keeps ElementName bindings working.
        page.Child = content;
        page.SetResourceReference(Border.BackgroundProperty, background);
        page.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
        TextElement.SetFontFamily(page, new FontFamily("Segoe UI Variable Text, Segoe UI"));
        TextElement.SetFontSize(page, 13);
        TextOptions.SetTextFormattingMode(page, TextFormattingMode.Display);
        return page;
    }

    /// <summary>The size a window with SizeToContent="Height" gives its content.</summary>
    internal static async Task<Size> LayoutToHeight(FrameworkElement page, double width)
    {
        await Layout(page, new Size(width, 2000));
        page.Measure(new Size(width, double.PositiveInfinity));
        var size = new Size(width, Math.Ceiling(page.DesiredSize.Height));
        await Layout(page, size);
        return size;
    }

    internal static async Task Layout(FrameworkElement page, Size size)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            page.Measure(size);
            page.Arrange(new Rect(size));
            page.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Background); // Lets bindings and scroll extents settle.
        }
    }

    // Keep the 100% pass last to restore the baseline for subsequent checks on the same page.
    internal static async IAsyncEnumerable<int> LayoutAtCommonScales(FrameworkElement page, Size size)
    {
        foreach (var percent in new[] { 125, 150, 200, 100 })
        {
            var scale = percent / 100d;
            VisualTreeHelper.SetRootDpi(page, new DpiScale(scale, scale));
            await Layout(page, size);
            yield return percent;
        }
    }

    /// <summary>The application only notifies open windows, so hand the new palette to the detached content.</summary>
    internal static void ApplyPalette(FrameworkElement page) =>
        page.Resources = new ResourceDictionary { MergedDictionaries = { Application.Current.Resources.MergedDictionaries[^1] } };

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    /// <summary>TextBlock.Text stays empty when the block is built from several runs.</summary>
    internal static string TextOf(TextBlock block) => new TextRange(block.ContentStart, block.ContentEnd).Text;

    internal static Rect Bounds(FrameworkElement part, Visual page) =>
        part.TransformToAncestor(page).TransformBounds(new Rect(part.RenderSize));

    internal static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    internal static void Save(Visual page, Size size, string name)
    {
        var dpi = VisualTreeHelper.GetDpi(page);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(size.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(page);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "capt-window-renders")).FullName;
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }
}
