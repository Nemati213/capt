using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Capt.Core;

public sealed record RecordingDocument(string Path, string Label, bool IsSummary = false);

/// <summary>One recording on disk. A temporary or unrelated file is never part of a recording.</summary>
public sealed class RecordingEntry
{
    private const string DatePattern = "yyyy-MM-dd_HH-mm-ss";
    private const string SummaryMarker = "<!-- Capt summary -->";
    private static readonly Regex CaptName = new(@"^(\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d_\d{3})_(\d+)$");
    private static readonly Regex LegacyName = new(@"^(.+)_(\d+)$");

    private RecordingEntry(string stem, DateTime date, string source, bool legacy)
    {
        Stem = stem;
        Date = date;
        Source = source;
        IsLegacy = legacy;
    }

    public string Stem { get; }
    public DateTime Date { get; }
    public string Source { get; }
    public bool IsLegacy { get; }
    public string Title => Date.ToString("d MMMM yyyy, HH:mm:ss", CultureInfo.GetCultureInfo("ru-RU"));
    public string Folder => Path.GetDirectoryName(Stem)!;
    private string Original => Stem + (IsLegacy ? "_live.txt" : ".live.txt");

    public static RecordingEntry FromCapt(string wav)
    {
        return ParseCapt(Path.ChangeExtension(Path.GetFullPath(wav), null)!)
            ?? throw new ArgumentException("Неизвестный формат имени записи.", nameof(wav));
    }

    private static RecordingEntry? ParseCapt(string stem)
    {
        var match = CaptName.Match(Path.GetFileName(stem));
        if (!match.Success || !TryDate(match.Groups[1].Value, DatePattern + "_fff", out var date)) return null;
        return new RecordingEntry(stem, date, "Capt · PID " + match.Groups[2].Value, false);
    }

    private static bool TryDate(string value, string format, out DateTime date) =>
        DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool Regular(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool RealFolder(string folder) => Directory.Exists(folder) &&
        (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0;

    public static List<RecordingEntry> List(string musicFolder, string? activeWav = null)
    {
        if (string.IsNullOrWhiteSpace(musicFolder)) return [];
        musicFolder = Path.GetFullPath(musicFolder);
        if (activeWav is not null) activeWav = Path.GetFullPath(activeWav);
        var result = new List<RecordingEntry>();
        var capt = Path.Combine(musicFolder, "Capt");
        var legacy = Path.Combine(musicFolder, "LoopbackLab");
        if (RealFolder(capt))
        {
            foreach (var stem in Stems(capt, ".live.txt"))
            {
                if (string.Equals(stem + ".wav", activeWav, StringComparison.OrdinalIgnoreCase)) continue;
                if (ParseCapt(stem) is { } entry) result.Add(entry);
            }
        }
        if (RealFolder(legacy))
        {
            foreach (var folder in Directory.EnumerateDirectories(legacy))
            {
                if (!TryDate(Path.GetFileName(folder), DatePattern, out var date) || !RealFolder(folder)) continue;
                foreach (var stem in Stems(folder, "_live.txt"))
                {
                    var name = Path.GetFileName(stem);
                    var match = LegacyName.Match(name);
                    if (name != "_system" && !match.Success) continue;
                    var source = name == "_system" ? "Системный звук" : match.Groups[1].Value.Replace('_', ' ');
                    result.Add(new RecordingEntry(stem, date, $"LoopbackLab · {source}", true));
                }
            }
        }
        return result.OrderByDescending(r => r.Date).ThenBy(r => r.Stem).ToList();
    }

    private static IEnumerable<string> Stems(string folder, string suffix)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if (!(file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                  file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) || !Regular(file)) continue;
            var stem = file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? file[..^suffix.Length] : Path.ChangeExtension(file, null)!;
            if (seen.Add(stem)) yield return stem;
        }
    }

    public List<RecordingDocument> Documents()
    {
        var docs = new List<RecordingDocument>();
        if (Regular(Stem + ".txt")) docs.Add(new(Stem + ".txt", "Расшифровка"));
        if (Regular(Original)) docs.Add(new(Original, "Исходный текст"));
        var prefix = Path.GetFileName(Stem) + ".summary-";
        foreach (var path in Directory.EnumerateFiles(Folder, "*.md").OrderDescending())
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !TryDate(name[prefix.Length..], DatePattern + "_fffffff", out var date) || !Regular(path)) continue;
            using var reader = File.OpenText(path);
            if (reader.ReadLine() == SummaryMarker)
                docs.Add(new(path, $"Конспект · {date:dd.MM.yyyy HH:mm:ss}", true));
        }
        return docs;
    }

    public static async Task<string> ReadAsync(RecordingDocument document)
    {
        if (!Regular(document.Path)) throw new IOException("Файл записи недоступен.");
        var text = await File.ReadAllTextAsync(document.Path).ConfigureAwait(false);
        return document.IsSummary && text.StartsWith(SummaryMarker, StringComparison.Ordinal)
            ? text[SummaryMarker.Length..].TrimStart() : text;
    }

    public async Task<string> SaveSummaryAsync(string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);
        if (!RealFolder(Folder) || (!Regular(Stem + ".txt") && !Regular(Original)))
            throw new IOException("Исходная запись недоступна.");
        var now = DateTime.Now;
        var markdown = $"{SummaryMarker}\n# Конспект записи от {Title}\n\n{answer.Trim()}\n";
        var temp = Path.Combine(Folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, markdown, new UTF8Encoding(false)).ConfigureAwait(false);
            for (var i = 0; ; i++)
            {
                var path = Stem + ".summary-" + now.AddTicks(i).ToString(DatePattern + "_fffffff", CultureInfo.InvariantCulture) + ".md";
                try { File.Move(temp, path); return path; }
                catch (IOException) when (File.Exists(path) && i < 100) { }
            }
        }
        finally { File.Delete(temp); }
    }

    public string Markdown(RecordingDocument document, string text) => document.IsSummary ? text :
        $"# {document.Label} от {Title}\n\n" + string.Join("\n\n", text.Split('\n', StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries)) + "\n";

    // Exact paths only. Keep the primary transcript until last if the operation is interrupted.
    public IReadOnlyList<string> FilesForRemoval()
    {
        if (!RealFolder(Folder)) throw new IOException("Папка записи недоступна.");
        var files = Documents().Where(d => d.IsSummary).Select(d => d.Path).ToList();
        if (IsLegacy && Regular(Stem + "_16k.wav")) files.Add(Stem + "_16k.wav");
        foreach (var file in new[] { Original, Stem + ".wav", Stem + ".txt" })
            if (Regular(file)) files.Add(file);
        return files;
    }
}
