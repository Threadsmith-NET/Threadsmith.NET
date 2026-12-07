namespace Threadsmith.Interaction.Presentation;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;

/// <summary>Correlates semantic check events and formats their transcript rows for any owning pane.</summary>
internal sealed class SemanticCheckTranscript
{
    private readonly Dictionary<(RunId Run, SemanticCheckId Check), SemanticCheckStarted> _pending = [];

    /// <summary>Gets whether an edit still owns active checks.</summary>
    internal bool IsWaiting(Guid effect) => _pending.Values.Any(check => check.EffectId == effect);

    /// <summary>Describes the checks outstanding at an edit deadline.</summary>
    internal List<PresentationTextItem> DescribeDeadline(Guid effect) =>
        DescribeOutstandingChecks(_pending.Values.Where(check => check.EffectId == effect), "incomplete at the final-feedback deadline");

    /// <summary>Returns the text and replacement identity for one semantic lifecycle event.</summary>
    internal (string? Text, EditFeedbackRow? Row) Project(IDomainEvent item, bool showDurations, TuiResourceLimits limits)
    {
        // Reserve visible post-edit rows and remember the exact owner for legacy completions.
        if (item is SemanticCheckStarted start)
        {
            _pending[(start.RunId, start.SemanticCheckId)] = start;
            return start.Phase == SemanticCheckPhase.PostMutation && GetEditFeedbackRow(start, start.EffectId) is { } row
                ? ($"{InteractionPresentationFormatter.GetSemanticCheckCaption(start.CheckName)}: post-edit check pending{Environment.NewLine}", row with { StartsCheck = true })
                : (null, null);
        }

        // A late completion can also identify its edit from the retained analysis.
        var completed = (SemanticCheckCompleted)item;
        var started = _pending.Remove((completed.RunId, completed.SemanticCheckId), out var pending)
            ? pending : new SemanticCheckStarted(completed.SessionId, completed.OccurredAt, completed.RunId, completed.SemanticCheckId, completed.Phase, completed.CheckName);
        var finished = GetEditFeedbackRow(started, completed.Analysis?.EffectId ?? started.EffectId);
        var text = InteractionPresentationFormatter.FormatSemanticCheckCompletion(started, completed, showDurations, limits);
        return (text, finished is null ? null : finished with { Revision = completed.Analysis?.Revision ?? 0 });
    }

    /// <summary>Describes checks still outstanding when their owner ends.</summary>
    internal List<PresentationTextItem> DescribeRunEnd(RunId runId) =>
        DescribeOutstandingChecks(_pending.Values.Where(check => check.RunId == runId), "result outstanding when the run ended");

    /// <summary>Releases correlation when the owner is no longer retained.</summary>
    internal void ForgetRun(RunId runId)
    {
        foreach (var key in _pending.Keys.Where(key => key.Run == runId).ToArray())
        {
            _pending.Remove(key);
        }
    }

    private static EditFeedbackRow? GetEditFeedbackRow(SemanticCheckStarted started, Guid? effectId)
    {
        // Historical and unrelated validation events retain their chronological position.
        if (effectId is not { } effect || effect == Guid.Empty)
        {
            return null;
        }

        // Only the edit engine's named phase checks can update these four rows.
        EditFeedbackStage? stage = (started.Phase, started.CheckName) switch
        {
            (SemanticCheckPhase.PreMutation, "advisory edit analysis") => EditFeedbackStage.PreCompiler,
            (SemanticCheckPhase.PreMutation, "advisory edit analyzers") => EditFeedbackStage.PreAnalyzer,
            (SemanticCheckPhase.PostMutation, "advisory edit analysis") => EditFeedbackStage.PostCompiler,
            (SemanticCheckPhase.PostMutation, "advisory edit analyzers") => EditFeedbackStage.PostAnalyzer,
            _ => null,
        };
        return stage is { } value ? new(effect, value, started.SemanticCheckId) : null;
    }

    private static List<PresentationTextItem> DescribeOutstandingChecks(IEnumerable<SemanticCheckStarted> checks, string status)
    {
        // Only committed-source checks have a visible pending row.
        var unfinished = new List<PresentationTextItem>();
        foreach (var check in checks)
        {
            if (check.Phase == SemanticCheckPhase.PostMutation && GetEditFeedbackRow(check, check.EffectId) is { } row)
            {
                var caption = InteractionPresentationFormatter.GetSemanticCheckCaption(check.CheckName);
                unfinished.Add(new([new($"{caption}: {status}{Environment.NewLine}", PresentationTextRole.Warning)]) { EditFeedback = row });
            }
        }

        // The next real completion replaces this status using its original check identity.
        return unfinished;
    }
}
