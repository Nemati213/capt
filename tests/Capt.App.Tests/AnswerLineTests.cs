using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// The Stealth answer line on the real desktop. The live test shows one line for a fraction of a second in the
/// top-left corner of the display under the pointer; the background sample stays in memory.
/// </summary>
public class AnswerLineTests
{
    private static readonly string OutputDirectory = Path.Combine(Path.GetTempPath(), "capt-window-renders");

    [Fact]
    public async Task EveryPaletteDrawsText()
    {
        await UiThread.Run(() =>
        {
            Directory.CreateDirectory(OutputDirectory);
            foreach (var palette in Enum.GetValues<AnswerPalette>())
            {
                var window = new AnswerLineWindow();
                try
                {
                    // Size the frame like AnswerPlacement does: 260×24 units at the display's scale.
                    window.Present(new PixelRect(-20000, -20000, 260, 24), palette, "", 1);
                    var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
                    var (width, height) = ((int)Math.Round(260 * scale), (int)Math.Round(24 * scale));
                    window.Present(new PixelRect(-20000, -20000, width, height), palette, "Ответ: 42 · строка", 1);
                    window.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var pixels = new byte[width * height * 4];
                    bitmap.CopyPixels(pixels, width * 4, 0);
                    var inked = Enumerable.Range(0, pixels.Length / 4).Count(index => pixels[index * 4 + 3] > 128);
                    Assert.True(inked > 100, $"{palette}: {inked} opaque pixels.");

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(OutputDirectory, $"answer-line-{palette}.png"));
                    encoder.Save(file);
                }
                finally
                {
                    window.Close();
                }
            }
            return Task.FromResult(true);
        });
    }

    [Theory]
    [InlineData(true, TextTint.White, 1.0)]
    [InlineData(false, TextTint.Black, 0.4)]
    public Task CursorTextDrawsOnlyLettersWithoutAPlate(bool shadow, TextTint tint, double opacity) =>
        UiThread.Run(() =>
    {
        var window = new AnswerLineWindow();
        try
        {
            var output = new TextOutputSettings
            {
                Destination = TextDestination.CursorCard, CursorTint = tint, CursorShadow = shadow,
                CursorLines = 6, CursorFontSize = 24
            };
            window.Present(new(-20000, -20000, 300, 226), AnswerPalette.LightOnDark, "", opacity, output);
            var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            var width = (int)Math.Round(300 * scale);
            var height = (int)Math.Round(226 * scale);
            window.Present(new(-20000, -20000, width, height), AnswerPalette.LightOnDark,
                "Текст\nВторая\nТретья\n4\n5\nШестая", opacity, output);
            window.UpdateLayout();
            Assert.Equal(shadow, window.Effect is not null);
            Assert.False(window.ShowActivated);
            Assert.False(window.ShowInTaskbar);
            var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            var visible = Enumerable.Range(0, width * height).Where(i => pixels[i * 4 + 3] != 0).ToArray();
            Assert.NotEmpty(visible);
            Assert.True(visible.All(i => i % width < width / 2), "The empty right half must be transparent.");
            Assert.True(visible.Max() / width > height * 0.68, "Last line missing.");
            if (!shadow) Assert.InRange(visible.Max(i => pixels[i * 4 + 3]), 98, 104);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task CursorLayoutGroupsLinesWithoutLosingTheLastPage() => UiThread.Run(() =>
    {
        var settings = new MemorySettingsStore();
        var output = settings.Current.AnswerOutput;
        output.Destination = TextDestination.CursorCard;
        output.CursorLines = 2;
        using var view = new AnswerLineView(settings);
        var pages = view.Prepare("один\nдва\nтри\nчетыре\nпять");
        Assert.Equal(["один\nдва", "три\nчетыре", "пять"], pages);
        output.CursorLines = 1;
        Assert.Equal(["один", "два"], view.Relayout("один\nдва"));
        return Task.CompletedTask;
    });

    [Fact]
    public async Task LiveLineKeepsFocusAndSitsInTheCorner()
    {
        await UiThread.Run(async () =>
        {
            var privacy = WindowPrivacy.Current;
            var wasEnabled = privacy.Enabled;
            privacy.SetProtection(true);
            try
            {
                await CheckLine();
            }
            finally { privacy.SetProtection(wasEnabled); }
        });
    }

    private static async Task CheckLine()
    {
        var settings = new MemorySettingsStore();
        settings.Current.AnswerOutput.Corner = nameof(AnswerCorner.TopLeft);
        using var view = new AnswerLineView(settings);
        var foreground = GetForegroundWindow();

        var lines = view.Prepare("Первая строка ответа. " + string.Concat(Enumerable.Repeat("Ещё текст. ", 30)));
        Assert.NotNull(lines);
        Assert.True(lines!.Count > 1);
        view.Show(lines[0], 0.8);
        await Task.Delay(150);

        var window = view.Window!;
        var handle = new WindowInteropHelper(window).Handle;
        Assert.True(GetWindowRect(handle, out var rect));
        var monitor = Monitors.UnderCursor()!;
        var scale = Desktop.Scale(monitor);
        var margin = (int)Math.Round(AnswerPlacement.MarginDip * scale);
        Assert.Equal(monitor.WorkArea.X + margin, rect.Left);
        Assert.Equal(monitor.WorkArea.Y + margin, rect.Top);
        Assert.Equal((int)Math.Round(AnswerPlacement.HeightDip * scale), rect.Bottom - rect.Top);
        Assert.False(window.IsActive);
        Assert.Equal(foreground, GetForegroundWindow());
        // Click-through and out of Alt+Tab.
        var style = GetWindowLongPtr(handle, -20).ToInt64();
        Assert.Equal(0x20, style & 0x20);
        Assert.Equal(0x80, style & 0x80);
        Assert.Equal(0x08000000, style & 0x08000000);

        view.Hide();
        Assert.False(window.IsVisible);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
}
