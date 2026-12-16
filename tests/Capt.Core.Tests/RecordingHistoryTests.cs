using Capt.Core;

namespace Capt.Core.Tests;

public sealed class RecordingHistoryTests : IDisposable
{
    private readonly DirectoryInfo _music = Directory.CreateTempSubdirectory("capt-history-");
    private const string Id = "2026-12-16_12-20-10_123_5555";

    private string Create(string relative, string body = "")
    {
        var path = Path.GetFullPath(Path.Combine(_music.FullName, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
        return path;
    }

    private List<RecordingEntry> List(string? active = null) => RecordingEntry.List(_music.FullName, active);

    [Fact]
    public void ListsOnlyCompletedRecordingsInDateOrder()
    {
        Assert.Empty(List());
        Create("Capt/notes.txt");
        Create("Capt/2026-02-31_23-00-00_000_123.txt");
        Create("Capt/" + Id + ".wav");
        Create("Capt/" + Id + ".txt");
        Create("Capt/" + Id + ".live.txt");
        Create("Capt/" + Id + "-export.md");
        Create("Other/" + Id + ".txt");
        var active = Create("Capt/2026-12-16_12-20-11_000_999.wav");
        Create("Capt/2026-12-16_12-20-11_000_999.txt");
        Create("LoopbackLab/2026-11-03_09-10-11/_system.wav");
        Create("LoopbackLab/2026-11-03_09-10-11/_system_16k.wav");
        var items = List(active.Replace('\\', '/'));
        Assert.Equal(2, items.Count);
        Assert.False(items[0].IsLegacy);
        Assert.Equal(2, items[0].Documents().Count);
        Assert.True(items[1].IsLegacy);
        Assert.Empty(items[1].Documents());
        Assert.Equal(3, List().Count);
        Assert.Equal(RecordingEntry.FromCapt(active).Stem, List()[0].Stem);
    }

    [Fact]
    public async Task LegacyBackupAndResampledAudioBelongToOneEntry()
    {
        const string stem = "LoopbackLab/2026-11-03_09-10-11/Player_App_414";
        var files = new[] {Create(stem + ".txt", "основная"), Create(stem + "_live.txt", "исходная"),
                           Create(stem + ".wav"), Create(stem + "_16k.wav")};
        var entry = Assert.Single(List());
        var docs = entry.Documents();
        Assert.Equal("основная", await RecordingEntry.ReadAsync(docs[0]));
        Assert.Equal("исходная", await RecordingEntry.ReadAsync(docs[1]));
        Assert.Equal(files.Order(), entry.FilesForRemoval().Order());
        Assert.Contains("Player App", entry.Source);
    }

    [Fact]
    public async Task IndependentVersionsAndExportsSurviveReanalysis()
    {
        var original = Create($"Capt/{Id}.txt", "текст\nещё строка");
        var entry = Assert.Single(List());
        var doc = Assert.Single(entry.Documents());
        var markdown = entry.Markdown(doc, await RecordingEntry.ReadAsync(doc));
        Assert.Contains("текст\n\nещё строка", markdown);
        var export = Create($"Capt/{Id}-export.md", markdown);
        var other = Create($"Capt/{Id}.summary-2026-12-16_12-30-10_1000000.md", "личные заметки");
        var unrelated = Create($"Capt/{Id}0.txt");
        var first = await entry.SaveSummaryAsync("**первый**");
        var second = await entry.SaveSummaryAsync("второй");
        Assert.NotEqual(first, second);
        var docs = entry.Documents();
        Assert.Equal(3, docs.Count);
        var summary = docs.Single(d => d.Path == first);
        var text = await RecordingEntry.ReadAsync(summary);
        Assert.Contains("**первый**", text);
        Assert.DoesNotContain("<!--", text);
        Assert.Equal(text, entry.Markdown(summary, text));
        Assert.Equal(new[] { original, first, second }.Order(), entry.FilesForRemoval().Order());
        foreach (var path in entry.FilesForRemoval()) File.Delete(path);
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(export));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task RetryWritesOnlyOneSummaryForOriginalRecording()
    {
        Create($"Capt/{Id}.txt", "первая запись");
        var entry = Assert.Single(List());
        var harness = new Harness();
        var session = harness.Create();
        harness.Client.Respond = () => throw new ProviderException("ошибка");
        await session.SendTranscriptAsync("первая запись", entry);
        Assert.Single(entry.Documents());
        Create("Capt/2026-12-16_12-21-10_500_999.txt", "вторая запись");
        harness.Client.Respond = () => "ответ первой записи";
        await session.RetryTranscriptAsync();
        Assert.Equal(session.SavedSummary, Assert.Single(entry.Documents().Where(d => d.IsSummary)).Path);
        Assert.Single(List().First().Documents());
        Assert.Equal("ответ первой записи", session.Answer);
        session.RecordingRemoved(entry);
        Assert.Null(session.SavedSummary);
        Assert.Null(session.Answer);
    }

    [Fact]
    public async Task MissingRecordingDoesNotLoseAnswerOrChargeTwice()
    {
        var text = Create($"Capt/{Id}.txt");
        var entry = Assert.Single(List());
        var harness = new Harness();
        var session = harness.Create();
        harness.Client.Respond = () => { File.Delete(text); return "результат"; };
        await session.SendTranscriptAsync("пример", entry);
        Assert.Equal("результат", session.ResultText);
        Assert.NotNull(session.SummaryError);
        Assert.False(session.CanRetryTranscript);
        Assert.Null(session.SavedSummary);
        Assert.Single(harness.Client.TranscriptCalls);
        Assert.Empty(Directory.GetFiles(entry.Folder));
    }

    [Fact]
    public async Task RemovingFailedRecordingForgetsItsPendingRetry()
    {
        Create($"Capt/{Id}.txt", "список вопросов");
        var entry = Assert.Single(List());
        var rig = new Harness();
        var session = rig.Create();
        rig.Client.Respond = () => throw new ProviderException("лимит");
        await session.SendTranscriptAsync("список вопросов", entry);
        Assert.True(session.CanRetryTranscript);
        session.RecordingRemoved(entry);
        await session.RetryTranscriptAsync();
        Assert.False(session.CanRetryTranscript);
        Assert.Single(rig.Client.TranscriptCalls);
    }

    public void Dispose() => _music.Delete(recursive: true);
}
