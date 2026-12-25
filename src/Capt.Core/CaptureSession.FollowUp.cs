namespace Capt.Core;

// No job or previous turn in the snapshot. A chain of follow-ups retains just the original inputs and one answer.
internal sealed record FollowUpInput(IReadOnlyList<Screenshot> Images, string Question, string? SystemPrompt, int Texts);
internal sealed record FollowUpTurn(string Answer, string Instruction);

internal sealed class FollowUpAnalysis(AnalysisSource source, ApiProvider provider, string model, FollowUpInput input,
    FollowUpTurn turn, AnswerLength length) : AnalysisRequest(source, provider, model)
{
    public override AnswerLength Length => length;
    public override FollowUpInput Input => input;
    internal override string MemoryQuestion => turn.Instruction;

    public override Task<string> RunAsync(IAnalysisClient client, string key, string model, Action<string> report,
        AnswerStream? stream, CancellationToken cancellation)
    {
        var options = new AnswerOptions(Length, stream) { FollowUp = turn };
        return input.Images.Count == 0
            ? client.AnalyzeTextAsync(input.Question, input.SystemPrompt, model, key, cancellation, options)
            : client.AnalyzeImagesAsync(input.Images, input.Question, input.SystemPrompt, model, key, cancellation, options);
    }
}

// A hidden picker can keep this description, never an answer or its attachments.
public sealed record FollowUpMenu(Guid Id, ApiProvider Provider, string Model, int Images, int Texts,
    IReadOnlyList<SystemPrompt> Commands);

public sealed partial class CaptureSession
{
    private sealed record AnswerContext(Guid Id, Guid Profile, AnalysisSource Source, ApiProvider Provider,
        string Model, FollowUpInput Input, string Answer);

    private AnswerContext? _context;
    private long _contextScope;

    public bool HasFollowUpContext => _context is { } context && context.Profile == _settings.Current.ActiveProfileId;
    public bool CanFollowUp => HasFollowUpContext && !_stopping && IsIdle && !IsUpdatingKey &&
        (_retry is null or FollowUpAnalysis) && _settings.Current.ActiveProfile.FollowUps.Count != 0;

    private void RaiseFollowUp()
    {
        Raise(nameof(HasFollowUpContext));
        Raise(nameof(CanFollowUp));
    }

    private void RememberAnswer(AnalysisRequest job, string model, string answer)
    {
        if (_stopping || job.ContextScope != _contextScope || _previewProfile != _settings.Current.ActiveProfileId ||
            string.IsNullOrWhiteSpace(answer)) return;
        _context = new(Guid.NewGuid(), _previewProfile, job.Source, job.Provider, model, job.Input, answer);
        RaiseFollowUp();
    }

    public void ResetFollowUp()
    {
        _contextScope++;
        _context = null;
        if (_retry is FollowUpAnalysis) ForgetRetry();
        RaiseFollowUp();
    }

    public FollowUpMenu? GetFollowUpMenu() => CanFollowUp && _context is { } context
        ? new(context.Id, context.Provider, context.Model, context.Input.Images.Count, context.Input.Texts,
            _settings.Current.ActiveProfile.FollowUps.Select(p => p.Copy()).ToArray())
        : null;

    public Task FollowUpAsync(Guid contextId, SystemPrompt command, Action? starting = null)
    {
        // The user may have changed profiles, edited the command or received another answer with the list open.
        if (!CanFollowUp || _context is not { } context || context.Id != contextId ||
            !_settings.Current.ActiveProfile.FollowUps.Any(p =>
                p.Id == command.Id && p.Name == command.Name && p.Text == command.Text))
            return Task.CompletedTask;
        var job = new FollowUpAnalysis(context.Source, context.Provider, context.Model, context.Input,
            new(context.Answer, command.Text), AnswerLength);
        return EnqueueAnalysis(job, starting);
    }

    /// <summary>The follow-up with this number in the profile's list, as in the picker. Counts from 1.</summary>
    public SystemPrompt? QuickFollowUp(int number) => _settings.Current.ActiveProfile.FollowUps.ElementAtOrDefault(number - 1);

    /// <summary>Asks for a follow-up of the last answer without opening the list.</summary>
    public Task FollowUpAsync(int number, Action? starting = null) =>
        _context is { } context && QuickFollowUp(number) is { } command
            ? FollowUpAsync(context.Id, command.Copy(), starting) : Task.CompletedTask;

    public void SetFollowUps(IEnumerable<SystemPrompt> commands)
    {
        var items = commands.Select(p => p.Copy()).ToList();
        if (items.Any(p => string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Text)) ||
            items.DistinctBy(p => p.Id).Count() != items.Count) throw new ArgumentException(nameof(commands));
        _settings.Update(s => s.ActiveProfile.FollowUps = items);
        RaiseFollowUp();
    }
}
