using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

/// <summary>How Capt reports the result of a keyboard command.</summary>
public enum CommandFeedback { Notification, Taskbar, ErrorsOnly, Off }

public enum AppTheme { System, Light, Dark }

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
    public AppTheme Theme { get; set; } = AppTheme.System;
    public string? OpenRouterModel { get; set; }
    public ApiProvider Provider { get; set; } = ApiProvider.OpenRouter;
    public string? GeminiModel { get; set; }
    public string? OpenRouterFallbackModel { get; set; }
    public string? GeminiFallbackModel { get; set; }
    public bool StealthMode { get; set; }
    public bool ReviewProfileOnEntry { get; set; }
    public bool AllowTranscriptSplitting { get; set; }
    public AnswerLength AnswerLength { get; set; }

    public ShortcutMap Shortcuts { get; set; } = new();

    public bool EnableCaptureProtection { get; set; } = true;
    public CommandFeedback CommandFeedback { get; set; }

    public SystemPromptPreferences SystemPrompts { get; set; } = new();
    public string? TranscriptTemplateId { get; set; }

    public List<StealthProfile> Profiles { get; set; } = [new()];
    public Guid ActiveProfileId { get; set; }

    public AppSettings() => ActiveProfileId = Profiles[0].Id;

    [JsonIgnore]
    public StealthProfile ActiveProfile => Profiles.First(profile => profile.Id == ActiveProfileId);

    [JsonIgnore]
    public TextOutputSettings AnswerOutput => ActiveProfile.AnswerOutput;

    public StealthProfile AddProfile(string name)
    {
        var profile = new StealthProfile
        {
            Name = name.Trim(),
            TranscriptProvider = Enum.IsDefined(Provider) ? Provider : ApiProvider.OpenRouter,
            TemplateId = TranscriptTemplate.All.FirstOrDefault(t => t.Id == TranscriptTemplateId)?.Id
                         ?? TranscriptTemplate.All[0].Id
        };
        Profiles.Add(profile);
        ActiveProfileId = profile.Id;
        return profile;
    }

    /// <summary>Saved window frames by window name: left, top, width, height in device-independent units.</summary>
    public Dictionary<string, double[]> WindowPlacements { get; set; } = new();
}

public interface ISettingsStore
{
    AppSettings Current { get; }

    /// <summary>Applies the change and writes it to disk.</summary>
    void Update(Action<AppSettings> change);

    bool TrySaveTheme(AppTheme theme)
    {
        Update(settings => settings.Theme = theme);
        return true;
    }

    bool TrySaveShortcuts(ShortcutMap map)
    {
        Update(settings => settings.Shortcuts = map);
        return true;
    }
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

    public bool TrySaveShortcuts(ShortcutMap map)
    {
        var previous = Current.Shortcuts;
        Current.Shortcuts = map;
        if (Write()) return true;
        Current.Shortcuts = previous;
        return false;
    }

    public bool TrySaveTheme(AppTheme theme)
    {
        var previous = Current.Theme;
        Current.Theme = theme;
        if (Write()) return true;
        Current.Theme = previous;
        return false;
    }

    private static AppSettings Read(string path)
    {
        try
        {
            // Older settings files omit Provider and use their existing OpenRouter credential.
            if (!File.Exists(path)) return new AppSettings { Provider = ApiProvider.Gemini };
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new();
            var settings = root.Deserialize<AppSettings>(JsonOptions)!;
            if (!Enum.IsDefined(settings.Theme)) settings.Theme = AppTheme.System;
            // Recreate collections so a damaged file cannot leave nulls or a case-sensitive dictionary behind.
            settings.Shortcuts ??= new();
            if (settings.CommandFeedback == CommandFeedback.Taskbar || !Enum.IsDefined(settings.CommandFeedback)) settings.CommandFeedback = CommandFeedback.Notification;
            settings.SystemPrompts ??= new();
            settings.SystemPrompts.Prompts = (settings.SystemPrompts.Prompts ?? [])
                .Where(prompt => prompt is not null).ToList();
            RestoreProfiles(settings, root);
            settings.WindowPlacements = new((settings.WindowPlacements ?? [])
                .Where(pair => pair.Value is { Length: 4 }));
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    // Only migrate the old display fields. Nothing in pre-profile settings authorizes sending text.
    private sealed record LegacyDisplay(int? StatusItemWidth, int? StatusItemScrollSpeed, int? StatusItemOpacityStep,
        bool StealthAnswerHideFullScreen, string? StealthAnswerCorner,
        Dictionary<string, int[]>? StealthAnswerAppPositions, int? StealthAnswerTextOpacity);

    private static void RestoreProfiles(AppSettings settings, JsonElement root)
    {
        settings.Profiles = (settings.Profiles ?? []).Where(p => p is not null).ToList();
        if (!root.TryGetProperty(nameof(AppSettings.Profiles), out _) || settings.Profiles.Count == 0)
        {
            var old = root.Deserialize<LegacyDisplay>(JsonOptions)!;
            settings.Profiles.Clear();
            settings.AddProfile("Основной").AnswerOutput = new()
            {
                Destination = TextDestination.Taskbar,
                StatusItemWidth = old.StatusItemWidth,
                StatusItemScrollSpeed = old.StatusItemScrollSpeed,
                StatusItemOpacityStep = old.StatusItemOpacityStep,
                HideFullScreen = old.StealthAnswerHideFullScreen,
                Corner = old.StealthAnswerCorner,
                AppPositions = old.StealthAnswerAppPositions ?? [],
                TextOpacity = old.StealthAnswerTextOpacity
            };
        }
        var ids = new HashSet<Guid>();
        foreach (var profile in settings.Profiles)
        {
            if (profile.Id == Guid.Empty || !ids.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid();
                ids.Add(profile.Id);
            }
            if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = $"Профиль {ids.Count}";
            profile.Normalize();
        }
        if (!ids.Contains(settings.ActiveProfileId))
        {
            settings.ActiveProfileId = settings.Profiles[0].Id;
            settings.ActiveProfile.AfterStop = AfterStopAction.SaveOnly;
            settings.ActiveProfile.AutoSendScreenshots = false;
            settings.ActiveProfile.AutoSendSelection = false;
        }
    }

    private bool Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(Current, JsonOptions));
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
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
