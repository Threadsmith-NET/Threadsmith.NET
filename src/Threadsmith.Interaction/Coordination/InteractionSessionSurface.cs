namespace Threadsmith.Interaction.Coordination;

using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Runs;
using Threadsmith.Interaction.Sessions;

/// <summary>Provides coordinator conveniences over the public semantic surface.</summary>
internal sealed class InteractionSessionSurface
{
    private readonly IInteractionSurface _surface;

    /// <summary>Current session owning the composer draft.</summary>
    internal Threadsmith.Core.SessionId? SessionId { get; set; }

    private string _prompt = "threadsmith > ";

    /// <summary>Initializes a new instance of the <see cref="InteractionSessionSurface" /> class.</summary>
    internal InteractionSessionSurface(IInteractionSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surface = surface;
    }

    /// <summary>Gets the public surface for fixed frontend-local contributions.</summary>
    internal IInteractionSurface Surface => _surface;

    /// <summary>Updates the next composer request label.</summary>
    internal Task SetPromptAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        _prompt = prompt;
        return Task.CompletedTask;
    }

    /// <summary>Reads the current composer request.</summary>
    internal Task<InteractionInput> ReadAsync(CancellationToken cancellationToken = default)
    {
        return ReadAsync(ComposerPurpose.Conversation, cancellationToken);
    }

    /// <summary>Reads a composer request for an explicit semantic purpose.</summary>
    internal Task<InteractionInput> ReadAsync(
        ComposerPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        return _surface.ReadComposerAsync(new ComposerRequest(_prompt, purpose) { SessionId = SessionId }, cancellationToken);
    }

    /// <summary>Begins active-run input when supported.</summary>
    internal IActiveRunInputLease? BeginActiveRunInput(TimeProvider timeProvider)
    {
        return _surface.BeginActiveRunInput(timeProvider);
    }

    /// <summary>Selects one ordered option and validates the returned stable identity.</summary>
    internal Task<int> SelectAsync(
        string title,
        IReadOnlyList<string> choices,
        CancellationToken cancellationToken = default)
    {
        return SelectAsync(title, choices, details: null, cancellationToken);
    }

    /// <summary>Selects an option while retaining review evidence in the same selection surface.</summary>
    internal Task<int> SelectAsync(
        string title,
        IReadOnlyList<string> choices,
        string? details,
        CancellationToken cancellationToken = default)
        => SelectAsync(title, choices, details, openReview: false, maximumPromptRows: 6, cancellationToken);

    /// <summary>Selects an option with an optional initially expanded review.</summary>
    internal Task<int> SelectAsync(
        string title,
        IReadOnlyList<string> choices,
        string? details,
        bool openReview,
        int maximumPromptRows,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(choices);
        if (choices.Count == 0)
        {
            throw new ArgumentException("At least one choice is required.", nameof(choices));
        }

        var options = choices
            .Select((label, index) => new InteractionSelectionOption(index.ToString(System.Globalization.CultureInfo.InvariantCulture), label))
            .ToArray();
        return SelectAsync(new InteractionSelectionRequest(title, options) { Details = details, OpenReview = openReview, MaximumPromptRows = maximumPromptRows }, cancellationToken);
    }

    /// <summary>Selects a structured option and validates its stable identity before returning its original index.</summary>
    internal async Task<int> SelectAsync(
        InteractionSelectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await _surface.SelectAsync(request, cancellationToken);
        if (result.IsCancelled)
        {
            if (result.SelectedOptionId is null)
            {
                return -1;
            }

            throw new InvalidOperationException("The cancelled interaction selection included an identity.");
        }

        if (result.SelectedOptionId is null)
        {
            throw new InvalidOperationException("The interaction surface returned no selection identity.");
        }

        for (var index = 0; index < request.Options.Count; index++)
        {
            if (string.Equals(result.SelectedOptionId, request.Options[index].Id, StringComparison.Ordinal))
            {
                return index;
            }
        }

        throw new InvalidOperationException("The interaction surface returned an unknown selection identity.");
    }

    /// <summary>Presents a simple transient status.</summary>
    internal Task ShowStatusUntilAsync(
        string text,
        Task operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
#pragma warning disable VSTHRD003 // The coordinator owns and separately observes the operation controlling activity.
        return _surface.PresentActivityUntilAsync(
            new InteractionActivity(text, TimeProvider.System.GetTimestamp(), ShowDuration: true, TimeProvider.System),
            operation,
            cancellationToken);
#pragma warning restore VSTHRD003
    }

    /// <summary>Presents a dynamic activity.</summary>
    internal Task ShowActivityUntilAsync(
        InteractionActivity activity,
        Task operation,
        CancellationToken cancellationToken = default)
    {
#pragma warning disable VSTHRD003 // The coordinator owns and separately observes the operation controlling activity.
        return _surface.PresentActivityUntilAsync(activity, operation, cancellationToken);
#pragma warning restore VSTHRD003
    }

    /// <summary>Presents one plain semantic segment.</summary>
    internal Task WriteAsync(
        string text,
        PresentationTextRole role = PresentationTextRole.Default,
        CancellationToken cancellationToken = default)
    {
        return WriteSegmentsAsync([new PresentationTextSegment(text, role)], cancellationToken);
    }

    /// <summary>Presents ordered semantic segments.</summary>
    internal Task WriteSegmentsAsync(
        IReadOnlyList<PresentationTextSegment> segments,
        CancellationToken cancellationToken = default)
    {
        return WriteOutputAsync([new PresentationTextItem(segments)], cancellationToken);
    }

    /// <summary>Presents ordered semantic output items.</summary>
    internal Task WriteOutputAsync(
        IReadOnlyList<PresentationItem> items,
        CancellationToken cancellationToken = default)
    {
        return _surface.PresentAsync(new PresentationBatch(items), cancellationToken);
    }

    /// <summary>Presents the structured status snapshot.</summary>
    internal Task ShowSessionStatusAsync(
        SessionStatusSnapshot status,
        CancellationToken cancellationToken = default)
    {
        return _surface.PresentSessionStatusAsync(status, cancellationToken);
    }
}

/// <summary>Coordinates presentation-only yields for non-primary composer prompts.</summary>
internal static class InteractionInputReader
{
    /// <summary>Reads a user interaction, retrying an empty-composer output yield.</summary>
    internal static async Task<InteractionInput> ReadSecondaryAsync(
        InteractionSessionSurface surface,
        string? prompt,
        PresentationTextRole promptRole,
        ComposerPurpose purpose,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(surface);
        while (true)
        {
            if (prompt is not null)
            {
                await surface.WriteAsync(prompt, promptRole, cancellationToken);
            }

            var input = await surface.ReadAsync(purpose, cancellationToken);
            if (input.Kind != InteractionInputKind.IdleOutputYield)
            {
                return input;
            }
        }
    }
}
