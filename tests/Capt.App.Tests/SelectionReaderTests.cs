using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using Capt.App.Platform;

namespace Capt.App.Tests;

/// <summary>Asks the real UI Automation about controls in a window that is never shown.</summary>
public sealed class SelectionReaderTests
{
    private static async Task WithControl(Func<FrameworkElement> create, Func<Func<AutomationElement?>, Task> check)
    {
        var source = await UiThread.Run(() =>
        {
            var hidden = new HwndSource(new HwndSourceParameters("capt-selection-test", 300, 200) { WindowStyle = 0 });
            hidden.RootVisual = create();
            return Task.FromResult(hidden);
        });
        try
        {
            await check(() => AutomationElement.FromHandle(source.Handle).FindFirst(TreeScope.Subtree,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "target")));
        }
        finally { await UiThread.Run(() => { source.Dispose(); return Task.CompletedTask; }); }
    }

    private static TextBox Box(string text, int start, int length)
    {
        var box = new TextBox { Name = "target", Text = text, AcceptsReturn = true };
        box.Select(start, length);
        return box;
    }

    [Fact]
    public Task ReadsOnlyTheSelectedPartWithItsLines() => WithControl(() => Box("до\r\n  один\r\nдва после", 4, 11), async find =>
    {
        var read = await new SelectionReader(find, () => 1).ReadAsync();
        Assert.Equal("  один\r\nдва", read?.Text);
        Assert.Null(read?.Problem);
    });

    [Fact]
    public Task WaitsForAProgramThatOpensItsTextAfterTheFirstQuestion() => WithControl(() => Box("один два", 5, 3), async find =>
    {
        var asked = 0;
        var read = await new SelectionReader(() => ++asked < 3 ? null : find(), () => 1).ReadAsync();
        Assert.Equal("два", read?.Text);
        Assert.Equal(3, asked);
    });

    [Fact]
    public Task NothingSelectedIsReportedWithoutQuotingTheText() => WithControl(() => Box("секрет", 0, 0), async find =>
    {
        var read = await new SelectionReader(find, () => 1).ReadAsync();
        Assert.Equal(new SelectionRead(null, SelectionReader.NotFound), read);
    });

    [Fact]
    public Task PasswordIsRefused() => WithControl(() =>
    {
        var box = new PasswordBox { Name = "target", Password = "секрет" };
        box.SelectAll();
        return box;
    }, async find =>
    {
        var read = await new SelectionReader(find, () => 1).ReadAsync();
        Assert.Equal(new SelectionRead(null, SelectionReader.Password), read);
    });

    [Fact]
    public Task TextIsDroppedWhenTheUserSwitchedToAnotherProgram() => WithControl(() => Box("чужое", 0, 5), async find =>
    {
        var window = 0;
        var read = await new SelectionReader(find, () => ++window).ReadAsync();
        Assert.Equal(new SelectionRead(null, SelectionReader.NotFound), read);
    });

    [Fact]
    public async Task HungProgramNeitherBlocksNorPilesUpReads()
    {
        using var release = new ManualResetEventSlim();
        var asked = 0;
        var reader = new SelectionReader(() => { asked++; release.Wait(); return null; }, () => 1);
        var first = reader.ReadAsync();
        Assert.Null(await reader.ReadAsync());
        Assert.Equal(new SelectionRead(null, SelectionReader.NoResponse), await first);
        Assert.Equal(new SelectionRead(null, SelectionReader.NoResponse), await reader.ReadAsync());
        Assert.Equal(1, asked);
        release.Set();
    }

    [Theory]
    [InlineData("а\rб\nв\r\nг", "а\r\nб\r\nв\r\nг")]
    [InlineData("рис\uFFFCунок", "рисунок")]
    public void LineEndsAndPicturesAreCleaned(string raw, string clean) => Assert.Equal(clean, SelectionReader.Clean(raw));
}
