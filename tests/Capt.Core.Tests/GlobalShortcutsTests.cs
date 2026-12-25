using Capt.Core;

namespace Capt.Core.Tests;

public class GlobalShortcutsTests
{
    private sealed class FakePlatform : IHotkeyPlatform
    {
        public Dictionary<int, Hotkey> Registered { get; } = [];
        public HashSet<Hotkey> Taken { get; } = [];
        public bool ModifiersDown { get; set; } = true;

        public bool Register(int id, Hotkey key)
        {
            if (Taken.Contains(key) || Registered.ContainsValue(key)) return false;
            Registered[id] = key;
            return true;
        }

        public void Unregister(int id) => Registered.Remove(id);

        public bool AreModifiersDown(HotkeyModifiers modifiers) => ModifiersDown;

        public int IdOf(ShortcutKey key) => Registered.Single(pair => pair.Value == new Hotkey(key)).Key;

        public bool Has(ShortcutKey key) => Registered.ContainsValue(new Hotkey(key));
    }

    private sealed class Rig
    {
        public FakePlatform Platform { get; } = new();
        public List<CaptAction> Actions { get; } = [];
        public List<StealthEvent> Events { get; } = [];
        public bool CanShowAnswer { get; set; } = true;
        public GlobalShortcuts Shortcuts { get; }

        public Rig(bool answerKeysEnabled = true) => Shortcuts = new GlobalShortcuts(
            Platform, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(10), answerKeysEnabled);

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
        rig.Platform.Taken.Add(new(ShortcutKey.B));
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
        ShortcutKey.M, ShortcutKey.Minus, ShortcutKey.Equal, ShortcutKey.Digit9, ShortcutKey.Digit0
    ];

    [Fact]
    public async Task StealthWithoutAnswerOrStatusKeysLeavesThemFree()
    {
        var rig = new Rig(answerKeysEnabled: false);
        rig.Start(stealth: true);
        rig.Shortcuts.SetAnswerPinned(true);
        await Task.Delay(100); // Longer than the retry interval: nothing is retried.

        Assert.All(AnswerLineKeys.Concat(StatusKeys),
                   key => Assert.False(rig.Platform.Has(key), $"Ctrl+Alt+{key} is held."));
        Assert.Empty(rig.Shortcuts.Unavailable);

        // Capture shortcuts still work.
        rig.Tap(ShortcutKey.R);
        Assert.Equal([CaptAction.CaptureRegion], rig.Actions);
    }

    [Fact]
    public async Task AnswerLineKeysWithoutStatusKeys()
    {
        var rig = new Rig();
        rig.Start(stealth: true);
        rig.Shortcuts.SetAnswerPinned(true);
        await Task.Delay(100);

        // Pinned, so ; and L are bound too.
        Assert.All(AnswerLineKeys, key => Assert.True(rig.Platform.Has(key), $"Ctrl+Alt+{key} is free."));
        Assert.All(StatusKeys, key => Assert.False(rig.Platform.Has(key), $"Ctrl+Alt+{key} is held."));
        Assert.Empty(rig.Shortcuts.Unavailable);

        rig.Tap(ShortcutKey.P);
        Assert.Contains(rig.Events, stealthEvent => stealthEvent is StealthEvent.TogglePin);
    }

    [Fact]
    public async Task TakenCaptureKeyFallsBackAndReturns()
    {
        var rig = new Rig();
        rig.Platform.Taken.Add(new(ShortcutKey.R));
        rig.Platform.Taken.Add(new(ShortcutKey.U));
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

        Assert.False(rig.Platform.Has(ShortcutKey.U));
        Assert.True(rig.Platform.Has(ShortcutKey.A));
        Assert.False(rig.Platform.Has(ShortcutKey.Left)); // Arrows only during a chord.
        Assert.False(rig.Platform.Has(ShortcutKey.Semicolon)); // Only while pinned.
        Assert.Empty(rig.Shortcuts.Unavailable);
        Assert.False(rig.Platform.Has(ShortcutKey.M));

        rig.Shortcuts.SetStealthEnabled(false);
        Assert.True(rig.Platform.Has(ShortcutKey.U));
        Assert.False(rig.Platform.Has(ShortcutKey.A));
    }

    [Fact]
    public void StealthSwitchTogglesOncePerPressInBothDirections()
    {
        var platform = new FakePlatform();
        var shortcuts = new GlobalShortcuts(platform);
        var stealth = false;
        shortcuts.Start(stealth, action =>
        {
            Assert.Equal(CaptAction.ToggleStealth, action);
            shortcuts.SetStealthEnabled(stealth = !stealth);
        }, _ => false);
        var id = platform.IdOf(ShortcutKey.T);

        foreach (var expected in new[] { true, false, true })
        {
            shortcuts.Handle(id, true);
            Assert.Equal(!expected, stealth); // Holding the keys changes nothing.
            shortcuts.Handle(id, false);
            Assert.Equal(expected, stealth);
            shortcuts.Handle(id, false);
            Assert.Equal(expected, stealth);
            Assert.Equal(id, platform.IdOf(ShortcutKey.T)); // Never handed back to Windows during the switch.
            Assert.Equal("Ctrl+Alt+T", shortcuts.ShortcutFor(CaptAction.ToggleStealth));
        }
        shortcuts.Stop();
    }

    [Fact]
    public void SharedKeysInStealth()
    {
        var rig = new Rig();
        rig.Start(stealth: true);

        rig.Tap(ShortcutKey.K);
        Assert.False(rig.Platform.Has(ShortcutKey.Comma));

        Assert.Empty(rig.Actions);
        Assert.Equal([new StealthEvent.Page(ShortcutDirection.Up)], rig.Events);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpokenQuestionStartsOnThePressAndOnlyOnce(bool stealth)
    {
        var rig = new Rig();
        rig.Start(stealth);
        rig.Press(ShortcutKey.Period);
        Assert.Equal([CaptAction.VoiceQuestion], rig.Actions);
        rig.Release(ShortcutKey.Period);
        Assert.Equal([CaptAction.VoiceQuestion], rig.Actions);
        rig.Press(ShortcutKey.Slash);
        Assert.Single(rig.Actions);
        rig.Release(ShortcutKey.Slash);
        Assert.Equal(CaptAction.TypeQuestion, rig.Actions[^1]);
        rig.Shortcuts.Stop();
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
        Assert.Equal(new StealthEvent.HideAnswer(Tap: true), rig.Events[^1]);
    }

    [Fact]
    public async Task AnswerTapHoldAndCancellationAreDistinct()
    {
        var rig = new Rig();
        rig.Start(true);
        rig.Tap(ShortcutKey.A);
        Assert.Equal(new StealthEvent.HideAnswer(Tap: true), rig.Events[^1]);
        rig.Press(ShortcutKey.A);
        await Task.Delay(390);
        rig.Release(ShortcutKey.A);
        Assert.Equal(new StealthEvent.HideAnswer(), rig.Events[^1]);
        rig.Press(ShortcutKey.A);
        rig.Shortcuts.CancelChord();
        Assert.Equal(new StealthEvent.HideAnswer(), rig.Events[^1]);
        rig.Shortcuts.Stop();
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
                     ShortcutKey.LeftBracket, ShortcutKey.RightBracket, ShortcutKey.J
                 })
            rig.Tap(key);
        Assert.False(rig.Platform.Has(ShortcutKey.M));

        Assert.Equal(
        [
            new StealthEvent.AdjustOpacity(-1),
            new StealthEvent.AdjustOpacity(1),
            new StealthEvent.Page(ShortcutDirection.Down),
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReassignAndDisableWithoutDeliveringOldRelease(bool stealth)
    {
        var rig = new Rig();
        rig.Start(stealth);
        var old = rig.Platform.IdOf(ShortcutKey.B);
        rig.Press(ShortcutKey.B);
        var store = new MemorySettingsStore();
        var recording = ShortcutCommand.For(CaptAction.ToggleRecording);
        var send = ShortcutCommand.For(CaptAction.SendTranscript);
        var map = new ShortcutMap { [recording] = new(ShortcutKey.F8, HotkeyModifiers.Shift), [send] = new(ShortcutKey.B) };
        Assert.Null(rig.Shortcuts.TryApply(map, store));
        rig.Shortcuts.Handle(old, false);
        Assert.Empty(rig.Actions);
        rig.Tap(ShortcutKey.B);
        var id = rig.Platform.Registered.Single(pair => pair.Value == map[recording]).Key;
        rig.Shortcuts.Handle(id, true);
        rig.Shortcuts.Handle(id, false);
        Assert.Equal([CaptAction.SendTranscript, CaptAction.ToggleRecording], rig.Actions);
        Assert.Equal("Shift+F8", rig.Shortcuts.ShortcutFor(CaptAction.ToggleRecording));
        map[recording] = null;
        Assert.Null(rig.Shortcuts.TryApply(map, store));
        Assert.Null(rig.Shortcuts.ShortcutFor(CaptAction.ToggleRecording));
        Assert.Empty(rig.Shortcuts.Unavailable);
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void FailedApplyRollsBackNewRegistrationsAndKeepsSettings()
    {
        var rig = new Rig();
        rig.Start(false);
        var map = new ShortcutMap
        {
            [ShortcutCommand.For(CaptAction.HideContent)] = new(ShortcutKey.F7),
            [ShortcutCommand.For(StealthKey.Pin)] = new(ShortcutKey.F8)
        };
        rig.Platform.Taken.Add(new(ShortcutKey.F8));
        var store = new MemorySettingsStore();
        Assert.Contains("F8", rig.Shortcuts.TryApply(map, store));
        Assert.Equal(0, store.Writes);
        Assert.False(rig.Platform.Has(ShortcutKey.F7));
        rig.Press(ShortcutKey.V);
        Assert.Equal([CaptAction.HideContent], rig.Actions);
        rig.Platform.Taken.Clear();
        var invalidPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        File.WriteAllText(invalidPath, "");
        try
        {
            var disk = new JsonSettingsStore(Path.Combine(invalidPath, "settings.json"));
            Assert.NotNull(rig.Shortcuts.TryApply(map, disk));
            Assert.Equal("Ctrl+Alt+V", disk.Current.Shortcuts.Label(CaptAction.HideContent));
            Assert.False(rig.Platform.Has(ShortcutKey.F7));
        }
        finally { File.Delete(invalidPath); }
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void EditingSuppressesActionsAndGlobalSwitchPreservesHide()
    {
        var rig = new Rig();
        rig.Start(false);
        var captured = new List<Hotkey>();
        rig.Shortcuts.Editing = key => { captured.Add(key); return true; };
        rig.Press(ShortcutKey.G);
        rig.Shortcuts.Editing = null;
        rig.Release(ShortcutKey.G);
        Assert.Equal([new Hotkey(ShortcutKey.G)], captured);
        Assert.Empty(rig.Actions);
        var map = new ShortcutMap { Enabled = false, [ShortcutCommand.For(CaptAction.HideContent)] = new(ShortcutKey.F6) };
        Assert.Null(rig.Shortcuts.TryApply(map, new MemorySettingsStore()));
        rig.Shortcuts.SetStealthEnabled(true);
        Assert.Single(rig.Platform.Registered);
        rig.Press(ShortcutKey.F6);
        Assert.Equal([CaptAction.HideContent], rig.Actions);
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void BufferRequestAndPickerCommandsWorkInBothModesAndLiveTranscriptOnlyInStealth()
    {
        var rig = new Rig();
        rig.Start(false);
        var shift = HotkeyModifiers.CtrlAlt | HotkeyModifiers.Shift;
        void Tap(Hotkey key)
        {
            var id = rig.Platform.Registered.Single(pair => pair.Value == key).Key;
            rig.Shortcuts.Handle(id, true);
            rig.Shortcuts.Handle(id, false);
        }

        Assert.Null(rig.Shortcuts.ShortcutFor(CaptAction.ToggleLiveTranscript));
        Assert.False(rig.Platform.Has(ShortcutKey.N));
        foreach (var stealth in new[] { false, true })
        {
            rig.Shortcuts.SetStealthEnabled(stealth);
            rig.Actions.Clear();
            Tap(new(ShortcutKey.G, shift));
            Tap(new(ShortcutKey.Backspace));
            Tap(new(ShortcutKey.Backspace, shift));
            Tap(new(ShortcutKey.B, shift));
            Tap(new(ShortcutKey.F));
            Tap(new(ShortcutKey.Y));
            Tap(new(ShortcutKey.Q));
            Tap(new(ShortcutKey.C));
            Tap(new(ShortcutKey.W));
            Tap(new(ShortcutKey.W, shift));
            Tap(new(ShortcutKey.I));
            Tap(new(ShortcutKey.I, shift));
            Tap(new(ShortcutKey.Slash));
            Tap(new(ShortcutKey.Slash, shift));
            Tap(new(ShortcutKey.R, shift));
            Tap(new(ShortcutKey.M, shift));
            Tap(new(ShortcutKey.Digit1));
            Tap(new(ShortcutKey.Digit4));
            Assert.Equal([CaptAction.RetryRequest, CaptAction.RemoveLastAttachment, CaptAction.ClearBuffer,
                CaptAction.PickSource, CaptAction.PickProfile, CaptAction.PickInstruction, CaptAction.CancelRequest,
                CaptAction.CopyAnswer, CaptAction.PickFollowUp, CaptAction.ResetFollowUp, CaptAction.AttachClipboardText,
                CaptAction.TakeSelectedText, CaptAction.TypeQuestion, CaptAction.SendRecent,
                CaptAction.RepeatRegion, CaptAction.ForgetDialog, CaptAction.FollowUp1, CaptAction.FollowUp4], rig.Actions);
        }
        Assert.Equal("Ctrl+Alt+N", rig.Shortcuts.ShortcutFor(CaptAction.ToggleLiveTranscript));
        rig.Actions.Clear();
        rig.Tap(ShortcutKey.N);
        Assert.Equal([CaptAction.ToggleLiveTranscript], rig.Actions);
        rig.Shortcuts.SetStealthEnabled(false);
        Assert.False(rig.Platform.Has(ShortcutKey.N));
        Assert.Equal("Ctrl+Alt+G", rig.Shortcuts.ShortcutFor(CaptAction.SendTranscript));
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void IndependentModeAssignmentsAndCustomChordModifiers()
    {
        var rig = new Rig();
        rig.Start(false);
        var map = new ShortcutMap
        {
            [ShortcutCommand.For(CaptAction.Settings)] = new(ShortcutKey.F8),
            [ShortcutCommand.For(StealthKey.Answer)] = new(ShortcutKey.F6, HotkeyModifiers.Ctrl)
        };
        Assert.Null(rig.Shortcuts.TryApply(map, new MemorySettingsStore()));
        rig.Tap(ShortcutKey.F8);
        rig.Shortcuts.SetStealthEnabled(true);
        Assert.False(rig.Platform.Has(ShortcutKey.F8));
        Assert.False(rig.Platform.Has(ShortcutKey.Comma));
        var id = rig.Platform.Registered.Single(pair => pair.Value.Key == ShortcutKey.F6).Key;
        rig.Shortcuts.Handle(id, true);
        var arrow = rig.Platform.Registered.Single(pair => pair.Value.Key == ShortcutKey.Up);
        Assert.Equal(HotkeyModifiers.Ctrl, arrow.Value.Modifiers);
        rig.Shortcuts.Handle(arrow.Key, true);
        rig.Shortcuts.Handle(id, false);
        Assert.Equal([CaptAction.Settings], rig.Actions);
        Assert.Contains(new StealthEvent.Page(ShortcutDirection.Up), rig.Events);
        Assert.False(rig.Shortcuts.IsChordActive);
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void DuplicateOrChordConflictCannotBeSavedAndFallbackNeverStealsAKey()
    {
        var rig = new Rig();
        rig.Platform.Taken.Add(new(ShortcutKey.R));
        rig.Start(false);
        var recording = ShortcutCommand.For(CaptAction.ToggleRecording);
        var map = new ShortcutMap { [recording] = new(ShortcutKey.G) };
        var store = new MemorySettingsStore();
        Assert.NotNull(rig.Shortcuts.TryApply(map, store));
        map[recording] = new(ShortcutKey.Left);
        Assert.NotNull(rig.Shortcuts.TryApply(map, store));
        Assert.Equal(0, store.Writes);
        map[recording] = new(ShortcutKey.E);
        Assert.Null(rig.Shortcuts.TryApply(map, store));
        Assert.Null(rig.Shortcuts.ShortcutFor(CaptAction.CaptureRegion));
        rig.Tap(ShortcutKey.E);
        Assert.Equal([CaptAction.ToggleRecording], rig.Actions);
        rig.Shortcuts.Stop();
    }

    [Fact]
    public void ShortcutSettingsRoundTripWithoutChangingProfiles()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Provider":1,"Shortcuts":{"Send":123,"ToggleRecording":"broken"}}""");
            var store = new JsonSettingsStore(path);
            Assert.Equal("Ctrl+Alt+B", store.Current.Shortcuts.Label(CaptAction.ToggleRecording));
            var id = store.Current.ActiveProfileId;
            var map = new ShortcutMap
            {
                [ShortcutCommand.For(CaptAction.ToggleRecording)] = new(ShortcutKey.F8, HotkeyModifiers.Shift),
                [ShortcutCommand.For(StealthKey.Pin)] = null
            };
            Assert.True(store.TrySaveShortcuts(map));
            var loaded = new JsonSettingsStore(path).Current;
            Assert.Equal(id, loaded.ActiveProfileId);
            Assert.Equal("Shift+F8", loaded.Shortcuts.Label(CaptAction.ToggleRecording));
            Assert.Null(loaded.Shortcuts[ShortcutCommand.For(StealthKey.Pin)]);
            foreach (var key in Enum.GetValues<ShortcutKey>())
            {
                var value = new Hotkey(key);
                if (!value.IsValid) continue;
                Assert.True(Hotkey.TryParse(value.ToString(), out var parsed));
                Assert.Equal(value, parsed);
            }
        }
        finally { File.Delete(path); }
    }
}
