using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

public sealed class SystemPrompt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";

    public SystemPrompt Copy() => new() { Id = Id, Name = Name, Text = Text };
}

public sealed class SystemPromptPreferences
{
    public List<SystemPrompt> Prompts { get; set; } = [];
    public Guid? ActiveId { get; set; }
}

/// <summary>
/// Everything Capt persists between launches, except the API key.
/// Values stay raw here; consumers clamp them to their valid ranges.
/// </summary>
public sealed class AppSettings
{
    public string? OpenRouterModel { get; set; }
    public ApiProvider Provider { get; set; } = ApiProvider.OpenRouter;
    public string? GeminiModel { get; set; }
    public bool StealthMode { get; set; }

    public bool EnableCaptureProtection { get; set; } = true;

    public SystemPromptPreferences SystemPrompts { get; set; } = new();
    public string? TranscriptTemplateId { get; set; }

    // Stealth status strip (the macOS menu bar button).
    public int? StatusItemWidth { get; set; }
    public int? StatusItemScrollSpeed { get; set; }
    public int? StatusItemOpacityStep { get; set; }

    // Stealth answer line.
    public bool StealthAnswerHideFullScreen { get; set; }
    public string? StealthAnswerCorner { get; set; }
    public Dictionary<string, int[]> StealthAnswerAppPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int? StealthAnswerTextOpacity { get; set; }

    /// <summary>Saved window frames by window name: left, top, width, height in device-independent units.</summary>
    public Dictionary<string, double[]> WindowPlacements { get; set; } = new();
}

public interface ISettingsStore
{
    AppSettings Current { get; }

    /// <summary>Applies the change and writes it to disk.</summary>
    void Update(Action<AppSettings> change);
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;

    public JsonSettingsStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Capt", "settings.json")) { }

    public JsonSettingsStore(string path)
    {
        _path = path;
        Current = Read(path);
    }

    public AppSettings Current { get; }

    public void Update(Action<AppSettings> change)
    {
        change(Current);
        Write();
    }

    private static AppSettings Read(string path)
    {
        try
        {
            // Older settings files omit Provider and use their existing OpenRouter credential.
            if (!File.Exists(path)) return new AppSettings { Provider = ApiProvider.Gemini };
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path), JsonOptions) ?? new();
            // Recreate collections so a damaged file cannot leave nulls or a case-sensitive dictionary behind.
            settings.SystemPrompts ??= new();
            settings.SystemPrompts.Prompts = (settings.SystemPrompts.Prompts ?? [])
                .Where(prompt => prompt is not null).ToList();
            settings.StealthAnswerAppPositions = new(
                (settings.StealthAnswerAppPositions ?? []).Where(pair => pair.Value is not null),
                StringComparer.OrdinalIgnoreCase);
            settings.WindowPlacements = new((settings.WindowPlacements ?? [])
                .Where(pair => pair.Value is { Length: 4 }));
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    private void Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(Current, JsonOptions));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Like UserDefaults, a failed write keeps the in-memory value for this session.
        }
    }
}

/// <summary>Keeps settings in memory only. Used by tests.</summary>
public sealed class MemorySettingsStore(AppSettings? settings = null) : ISettingsStore
{
    public AppSettings Current { get; } = settings ?? new AppSettings();
    public int Writes { get; private set; }

    public void Update(Action<AppSettings> change)
    {
        change(Current);
        Writes++;
    }
}
