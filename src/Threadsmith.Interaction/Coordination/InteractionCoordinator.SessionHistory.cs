namespace Threadsmith.Interaction.Coordination;

using Threadsmith.Core;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;

/// <summary>Restores archived visible messages through the ordinary semantic presentation path.</summary>
public sealed partial class InteractionCoordinator
{
    private Task<ConversationStateSnapshot> GetResumedConversationHistoryAsync(
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        return _presenter.GetConversationHistoryAsync(
            sessionId,
            new ConversationHistoryWindow(
                _displayOptions.Limits.MaximumTranscriptLines,
                Math.Max(1, _displayOptions.Limits.MaximumTranscriptBytes / 4)),
            cancellationToken);
    }

    private async Task PresentResumedConversationAsync(
        ConversationStateSnapshot history,
        SessionTransitionResult transition,
        PresentationBlockSpacing blockSpacing,
        CancellationToken cancellationToken)
    {
        var collector = new ModelAnswerCollector(_displayOptions.RenderMarkdown, limits: _displayOptions.Limits.Markdown);
        var restorationWarnings = transition.Warnings.Concat(history.Warnings).Distinct().ToArray();
        var warnings = restorationWarnings.Length == 0
            ? string.Empty
            : "\nWarning: " + string.Join(" ", restorationWarnings);
        var availability = transition.ActiveSession.IsWritable ? string.Empty : " (read-only; new requests are unavailable)";
        var role = restorationWarnings.Length == 0 && transition.ActiveSession.IsWritable ? PresentationTextRole.Status : PresentationTextRole.Warning;
        var output = new List<PresentationItem>
        {
            new PresentationTextItem([new($"Threadsmith: Resumed session {history.SessionId.Value:D}{availability}.{warnings}\n", role)]),
        };

        // Rebuild visible messages through the ordinary user-input and answer presentation paths.
        foreach (var message in history.Messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = message.Content ?? "[Saved message content is no longer available.]";
            switch (message.Role)
            {
                case ConversationRole.User:
                    output.Add(new PresentationUserInputItem("You > ", content));
                    break;
                case ConversationRole.Assistant:
                    if (collector.Append(content) is { } source)
                    {
                        output.Add(source);
                    }

                    if (collector.Flush(cancellationToken) is { } answer)
                    {
                        output.Add(answer);
                    }

                    break;
            }
        }

        // Resume replaces the visible transcript. Seed live block spacing from its last rendered item.
        blockSpacing.Observe(output[^1] switch
        {
            PresentationMarkdownItem markdown => markdown.RawSource,
            PresentationSourceItem source => source.SafeSource,
            PresentationUserInputItem input => input.Text + "\n",
            PresentationTextItem header => header.Segments[^1].Text,
            _ => throw new InvalidOperationException("Unexpected resumed conversation item."),
        });
        await _surface.Surface.PresentAsync(new PresentationBatch(output) { ReplaceOutput = true }, cancellationToken);
    }
}
