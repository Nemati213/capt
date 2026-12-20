using Capt.Core;

namespace Capt.Core.Tests;

public class GlobalShortcutsTests
{
    private sealed class FakePlatform : IHotkeyPlatform
    {
        public Dictionary<int, ShortcutKey> Registered { get; } = [];
        public HashSet<ShortcutKey> Taken { get; } = [];
        public bool ModifiersDown { get; set; } = true;

        public bool Register(int id, ShortcutKey key)
        {
            if (Taken.Contains(key) || Registered.ContainsValue(key)) return false;
            Registered[id] = key;
            return true;
        }

        public void Unregister(int id) => Registered.Remove(id);

        public bool AreModifiersDown() => ModifiersDown;

        public int IdOf(ShortcutKey key) => Registered.Single(pair => pair.Value == key).Key;

        public bool Has(ShortcutKey key) => Registered.ContainsValue(key);
    }

    private sealed class Rig
    {
        public FakePlatform Platform { get; } = new();
        public List<CaptAction> Actions { get; } = [];
        public List<StealthEvent> Events { get; } = [];
        public bool CanShowAnswer { get; set; } = true;
        public GlobalShortcuts Shortcuts { get; }

        public Rig(bool answerKeysEnabled = true, bool statusKeysEnabled = true) => Shortcuts = new GlobalShortcuts(
            Platform, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(10), answerKeysEnabled, statusKeysEnabled);

        public void Start(bool stealth) => Shortcuts.Start(stealth, Actions.Add, stealthEvent =>
        {
            Events.Add(stealthEvent);
            return stealthEvent is not StealthEvent.ShowAnswer || CanShowAnswer;
        });

        public void Press(ShortcutKey key) => Shortcuts.Handle(Platform.IdOf(key), true);
        public void Release(ShortcutKey key) => Shortcuts.Handle(Platform.IdOf(key), false);

        public void Tap(ShortcutKey key)
        {
            var id = Platform.IdOf(key);
            Shortcuts.Handle(id, true);
            Shortcuts.Handle(id, false);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HideRunsImmediatelyAndNeverOnRelease(bool stealth)
    {
        var rig = new Rig();
        rig.Start(stealth);
        Assert.Equal("Ctrl+Alt+V", rig.Shortcuts.ShortcutFor(CaptAction.HideContent));
        rig.Press(ShortcutKey.V);
        Assert.Equal([CaptAction.HideContent], rig.Actions);
        rig.Shortcuts.SetStealthEnabled(!stealth);
        rig.Release(ShortcutKey.V);
        Assert.Single(rig.Actions);
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void NormalCommandsRunOnRelease()
    {
        var rig = new Rig();
        rig.Start(stealth: false);

        rig.Press(ShortcutKey.R);
        Assert.Empty(rig.Actions);
        rig.Release(ShortcutKey.R);
        Assert.Equal([CaptAction.CaptureRegion], rig.Actions);
        rig.Tap(ShortcutKey.G);
        Assert.Equal([CaptAction.CaptureRegion, CaptAction.SendTranscript], rig.Actions);
        Assert.Empty(rig.Shortcuts.Unavailable);
        Assert.Equal("Ctrl+Alt+R", rig.Shortcuts.ShortcutFor(CaptAction.CaptureRegion));
        Assert.False(rig.Platform.Has(ShortcutKey.A)); // Stealth keys stay free in normal mode.
    }

    [Fact]
    public void TranscriptShortcutStaysRegisteredAcrossStopAndModeChanges()
    {
        var rig = new Rig();
        rig.Start(stealth: true);
        var id = rig.Platform.IdOf(ShortcutKey.G);
        rig.Tap(ShortcutKey.B);
        rig.Tap(ShortcutKey.G);
        rig.Tap(ShortcutKey.B);
        rig.Tap(ShortcutKey.G);
        rig.Shortcuts.SetStealthEnabled(false);
        Assert.Equal(id, rig.Platform.IdOf(ShortcutKey.G));
        rig.Tap(ShortcutKey.G);
        rig.Shortcuts.Stop();
        Assert.False(rig.Platform.Has(ShortcutKey.G));
        Assert.Equal([CaptAction.ToggleRecording, CaptAction.SendTranscript, CaptAction.ToggleRecording,
                      CaptAction.SendTranscript, CaptAction.SendTranscript], rig.Actions);
    }

    [Fact]
    public void RecordingRunsOnceOnReleaseAcrossModes()
    {
        var rig = new Rig();
        rig.Start(stealth: false);
        var id = rig.Platform.IdOf(ShortcutKey.B);
        rig.Press(ShortcutKey.B);
        Assert.Empty(rig.Actions);
        rig.Release(ShortcutKey.B);
        rig.Shortcuts.SetStealthEnabled(true);
        Assert.Equal(id, rig.Platform.IdOf(ShortcutKey.B));
        Assert.Equal("Ctrl+Alt+B", rig.Shortcuts.ShortcutFor(CaptAction.ToggleRecording));
        rig.Tap(ShortcutKey.B);
        rig.Shortcuts.SetStealthEnabled(false);
        rig.Tap(ShortcutKey.B);
        rig.Shortcuts.Stop();
        Assert.False(rig.Platform.Has(ShortcutKey.B));
        rig.Shortcuts.Handle(id, false);
        Assert.Equal(Enumerable.Repeat(CaptAction.ToggleRecording, 3), rig.Actions);
        Assert.Empty(rig.Events);
    }

    [Fact]
    public void UnavailableRecordingShortcutIsReportedAndRetriedInStealth()
    {
        var rig = new Rig();
        rig.Platform.Taken.Add(ShortcutKey.B);
        rig.Start(stealth: true);
        Assert.Equal(["Ctrl+Alt+B"], rig.Shortcuts.Unavailable);
        Assert.Null(rig.Shortcuts.ShortcutFor(CaptAction.ToggleRecording));
        rig.Platform.Taken.Clear();
        rig.Shortcuts.SetStealthEnabled(true);
        rig.Tap(ShortcutKey.B);
        Assert.Equal([CaptAction.ToggleRecording], rig.Actions);
        Assert.Empty(rig.Shortcuts.Unavailable);
        rig.Shortcuts.Stop();
    }

    private static readonly ShortcutKey[] AnswerLineKeys =
    [
        ShortcutKey.A, ShortcutKey.Z, ShortcutKey.X, ShortcutKey.J, ShortcutKey.L, ShortcutKey.P,
        ShortcutKey.Semicolon, ShortcutKey.LeftBracket, ShortcutKey.RightBracket
    ];

    private static readonly ShortcutKey[] StatusKeys =
    [
        ShortcutKey.M, ShortcutKey.Period, ShortcutKey.Minus, ShortcutKey.Equal, ShortcutKey.Digit9, ShortcutKey.Digit0
    ];

    [Fact]
    public async Task StealthWithoutAnswerOrStatusKeysLeavesThemFree()
    {
        var rig = new Rig(answerKeysEnabled: false, statusKeysEnabled: false);
        rig.Start(stealth: true);
        rig.Shortcuts.SetAnswerPinned(true);
        await Task.Delay(100); // Longer than the retry interval: nothing is retried.

        Assert.All(AnswerLineKeys.Concat(StatusKeys),
                   key => Assert.False(rig.Platform.Has(key), $"Ctrl+Alt+{key} is held."));
        Assert.Empty(rig.Shortcuts.Unavailable);
        Assert.Null(rig.Shortcuts.MenuAnswerShortcut);

        // Capture shortcuts still work.
        rig.Tap(ShortcutKey.R);
        Assert.Equal([CaptAction.CaptureRegion], rig.Actions);
    }

    [Fact]
    public async Task AnswerLineKeysWithoutStatusKeys()
    {
        var rig = new Rig(statusKeysEnabled: false);
        rig.Start(stealth: true);
        rig.Shortcuts.SetAnswerPinned(true);
        await Task.Delay(100);

        // Pinned, so ; and L are bound too.
        Assert.All(AnswerLineKeys, key => Assert.True(rig.Platform.Has(key), $"Ctrl+Alt+{key} is free."));
        Assert.All(StatusKeys, key => Assert.False(rig.Platform.Has(key), $"Ctrl+Alt+{key} is held."));
        Assert.Empty(rig.Shortcuts.Unavailable);
        Assert.Null(rig.Shortcuts.MenuAnswerShortcut);

        rig.Tap(ShortcutKey.P);
        Assert.Contains(rig.Events, stealthEvent => stealthEvent is StealthEvent.TogglePin);
    }

    [Fact]
    public async Task TakenCaptureKeyFallsBackAndReturns()
    {
        var rig = new Rig();
        rig.Platform.Taken.Add(ShortcutKey.R);
        rig.Platform.Taken.Add(ShortcutKey.U);
        rig.Start(stealth: false);

        Assert.Equal("Ctrl+Alt+E", rig.Shortcuts.ShortcutFor(CaptAction.CaptureRegion));
        Assert.Null(rig.Shortcuts.ShortcutFor(CaptAction.Quit));
        Assert.Equal(["Ctrl+Alt+U"], rig.Shortcuts.Unavailable);
        rig.Tap(ShortcutKey.E);
        Assert.Equal([CaptAction.CaptureRegion], rig.Actions);

        rig.Platform.Taken.Clear();
        await Task.Delay(200);

        Assert.Equal("Ctrl+Alt+R", rig.Shortcuts.ShortcutFor(CaptAction.CaptureRegion));
        Assert.False(rig.Platform.Has(ShortcutKey.E));
        Assert.Equal("Ctrl+Alt+U", rig.Shortcuts.ShortcutFor(CaptAction.Quit));
        Assert.Empty(rig.Shortcuts.Unavailable);
    }

    [Fact]
    public void StealthReleasesMenuOnlyKeysWithoutReportingThem()
    {
        var rig = new Rig();
        rig.Start(stealth: false);
        rig.Shortcuts.SetStealthEnabled(true);

        Assert.False(rig.Platform.Has(ShortcutKey.T));
        Assert.False(rig.Platform.Has(ShortcutKey.U));
        Assert.True(rig.Platform.Has(ShortcutKey.A));
        Assert.False(rig.Platform.Has(ShortcutKey.Left)); // Arrows only during a chord.
        Assert.False(rig.Platform.Has(ShortcutKey.Semicolon)); // Only while pinned.
        Assert.Empty(rig.Shortcuts.Unavailable);
        Assert.Equal("Ctrl+Alt+M", rig.Shortcuts.MenuAnswerShortcut);

        rig.Shortcuts.SetStealthEnabled(false);
        Assert.True(rig.Platform.Has(ShortcutKey.T));
        Assert.False(rig.Platform.Has(ShortcutKey.A));
    }

    [Fact]
    public void SharedKeysInStealth()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        rig.Tap(ShortcutKey.K);
        rig.Tap(ShortcutKey.Comma);

        Assert.Empty(rig.Actions);
        Assert.Equal([new StealthEvent.Page(ShortcutDirection.Up), new StealthEvent.AdjustMenuOpacity(-1)], rig.Events);
    }

    [Fact]
    public void HoldingAShowsAnswerAndArrowsPage()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        rig.Press(ShortcutKey.A);
        Assert.True(rig.Shortcuts.IsChordActive);
        Assert.True(rig.Platform.Has(ShortcutKey.Left));
        Assert.True(rig.Platform.Has(ShortcutKey.H));
        Assert.True(rig.Platform.Has(ShortcutKey.L));
        rig.Press(ShortcutKey.Right);
        rig.Press(ShortcutKey.H);
        rig.Press(ShortcutKey.L);
        rig.Release(ShortcutKey.L); // After paging, releasing L must not start auto-scroll.
        rig.Release(ShortcutKey.A);

        Assert.Equal(
        [
            new StealthEvent.AnswerShortcutPressed(),
            new StealthEvent.ShowAnswer(),
            new StealthEvent.Page(ShortcutDirection.Right),
            new StealthEvent.Page(ShortcutDirection.Left),
            new StealthEvent.Page(ShortcutDirection.Right),
            new StealthEvent.HideAnswer()
        ], rig.Events);
        Assert.False(rig.Shortcuts.IsChordActive);
        Assert.False(rig.Platform.Has(ShortcutKey.Left));
        Assert.False(rig.Platform.Has(ShortcutKey.L));
    }

    [Fact]
    public void NoChordWhenNothingToShow()
    {
        var rig = new Rig { CanShowAnswer = false };
        rig.Start(stealth: true);

        rig.Press(ShortcutKey.A);

        Assert.False(rig.Shortcuts.IsChordActive);
        Assert.False(rig.Platform.Has(ShortcutKey.Left));
    }

    [Fact]
    public void CornerAndNudgeChords()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        rig.Press(ShortcutKey.Z);
        rig.Press(ShortcutKey.Up);
        Assert.False(rig.Platform.Has(ShortcutKey.H)); // H pages only while A is held.
        rig.Release(ShortcutKey.Z);
        rig.Press(ShortcutKey.X);
        rig.Press(ShortcutKey.Left);
        rig.Release(ShortcutKey.X);

        Assert.Equal(
        [
            new StealthEvent.BeginPositioning(),
            new StealthEvent.SetCorner(ShortcutDirection.Up),
            new StealthEvent.BeginPositioning(),
            new StealthEvent.Nudge(ShortcutDirection.Left)
        ], rig.Events);
    }

    [Fact]
    public async Task ReleasingModifiersEndsChord()
    {
        var rig = new Rig();
        rig.Start(stealth: true);
        rig.Press(ShortcutKey.A);

        rig.Platform.ModifiersDown = false;
        await Task.Delay(150);

        Assert.False(rig.Shortcuts.IsChordActive);
        Assert.Equal(new StealthEvent.HideAnswer(), rig.Events[^1]);
    }

    [Fact]
    public void PinningRegistersExtendAndScroll()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        rig.Tap(ShortcutKey.P);
        rig.Shortcuts.SetAnswerPinned(true);
        Assert.True(rig.Platform.Has(ShortcutKey.Semicolon));
        Assert.True(rig.Platform.Has(ShortcutKey.L));

        rig.Tap(ShortcutKey.Semicolon);
        rig.Tap(ShortcutKey.L);
        rig.Shortcuts.SetAnswerPinned(false);

        Assert.Equal(
        [
            new StealthEvent.AnswerShortcutPressed(),
            new StealthEvent.TogglePin(),
            new StealthEvent.ExtendPin(),
            new StealthEvent.ScrollAnswer()
        ], rig.Events);
        Assert.False(rig.Platform.Has(ShortcutKey.Semicolon));
        Assert.False(rig.Platform.Has(ShortcutKey.L));
    }

    [Fact]
    public void ReleaseOnlyAdjustments()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        foreach (var key in new[]
                 {
                     ShortcutKey.LeftBracket, ShortcutKey.RightBracket, ShortcutKey.Period, ShortcutKey.Minus,
                     ShortcutKey.Equal, ShortcutKey.Digit9, ShortcutKey.Digit0, ShortcutKey.J
                 })
            rig.Tap(key);
        rig.Tap(ShortcutKey.M);

        Assert.Equal(
        [
            new StealthEvent.AdjustOpacity(-1),
            new StealthEvent.AdjustOpacity(1),
            new StealthEvent.AdjustMenuOpacity(1),
            new StealthEvent.AdjustMenuWidth(-1),
            new StealthEvent.AdjustMenuWidth(1),
            new StealthEvent.AdjustMenuSpeed(-1),
            new StealthEvent.AdjustMenuSpeed(1),
            new StealthEvent.Page(ShortcutDirection.Down),
            new StealthEvent.AnswerShortcutPressed(),
            new StealthEvent.ToggleMenuAnswer()
        ], rig.Events);
    }

    [Fact]
    public void StopReleasesEverything()
    {
        var rig = new Rig();
        rig.Start(stealth: true);
        rig.Shortcuts.Stop();
        Assert.Empty(rig.Platform.Registered);
    }
}
