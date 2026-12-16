using System.Globalization;
using Capt.App.Capture;
using Capt.Core;

namespace Capt.App.Tests;

internal static class CaptureProbe
{
    internal const int SampleSize = 8;

    internal static async Task<int> Main(string[] args)
    {
        if (args is not ["--capture-probe", var backend, var x, var y, var rgb])
        {
            Console.Error.WriteLine("Run tests with dotnet test.");
            return 2;
        }

        var area = new PixelRect(int.Parse(x, CultureInfo.InvariantCulture),
            int.Parse(y, CultureInfo.InvariantCulture), SampleSize, SampleSize);
        // This process owns no windows. GdiScreenCapture cannot cloak the test runner's HWNDs.
        var pixels = backend switch
        {
            "gdi" => GdiScreenCapture.SampleBackground(area, area.Width, area.Height),
            "wgc" => await GraphicsCaptureProbe.SampleAsync(area),
            _ => throw new ArgumentException($"Unknown capture backend: {backend}")
        };
        var expected = Convert.FromHexString(rgb);
        var matching = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 2] == expected[0] && pixels[i + 1] == expected[1] && pixels[i] == expected[2])
                matching++;
        }

        var pixelCount = area.Width * area.Height;
        if (matching == pixelCount) return 0;
        Console.Error.WriteLine($"Expected RGB #{rgb} in all {pixelCount} pixels, found {matching} matches. "
            + $"First pixel: #{pixels[2]:X2}{pixels[1]:X2}{pixels[0]:X2}.");
        return 1;
    }
}
