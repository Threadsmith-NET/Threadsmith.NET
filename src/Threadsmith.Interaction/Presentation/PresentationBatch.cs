namespace Threadsmith.Interaction.Presentation;

using System.Text.Json.Serialization;
using Threadsmith.Core;
using Threadsmith.Interaction.Markdown;

/// <summary>Base type for one bounded semantic presentation item.</summary>
public abstract record PresentationItem;

/// <summary>A committed user message using the same echo layout as live composer input.</summary>
/// <param name="Prompt">Visible prompt label.</param>
/// <param name="Text">Visible user-authored content.</param>
public sealed record PresentationUserInputItem(string Prompt, string Text) : PresentationItem;

/// <summary>Visual order of an applied edit and the compiler and analyzer work it owns.</summary>
public enum EditFeedbackStage
{
    /// <summary>Compiler admission result.</summary>
    PreCompiler,

    /// <summary>Analyzer admission result.</summary>
    PreAnalyzer,

    /// <summary>Authoritative disk receipt.</summary>
    Applied,

    /// <summary>Committed-source compiler check.</summary>
    PostCompiler,

    /// <summary>Committed-source analyzer check.</summary>
    PostAnalyzer,

    /// <summary>Tool completion after verified committed results.</summary>
    Completed,
}

/// <summary>Identifies an edit-owned row for interactive updates and retained replay.</summary>
public sealed record EditFeedbackRow(Guid EffectId, EditFeedbackStage Stage, SemanticCheckId? CheckId = null, bool StartsCheck = false, long? Revision = null);

/// <summary>Already projected semantic text segments.</summary>
/// <param name="Segments">Ordered terminal-neutral segments.</param>
public sealed record PresentationTextItem(IReadOnlyList<PresentationTextSegment> Segments) : PresentationItem
{
    /// <summary>Gets the edit and phase that own this transcript entry.</summary>
    public EditFeedbackRow? EditFeedback { get; init; }

    /// <summary>Requests an empty ordinary composer to yield for pending host work without discarding drafts.</summary>
    public bool WakeIdleInput { get; init; }

    /// <summary>Gets an optional transient echo for notification-capable frontends; the segments remain the output record.</summary>
    public PresentationNotification? Notification { get; init; }

    /// <summary>Optional host-owned disclosure; Segments remain the complete output for noninteractive consumers.</summary>
    public PresentationDisclosure? Disclosure { get; init; }

    /// <summary>Gets bounded exact source for live interactive inspection only.</summary>
    [JsonIgnore]
    public ToolSourceDetail? SourceDetail { get; init; }

    /// <summary>Gets whether the last detail line is the formatter's empty tool detail placeholder.</summary>
    [JsonIgnore]
    internal bool EndsWithToolDetailPlaceholder { get; init; }
}

/// <summary>Stable identity and concise header for an expandable host output block.</summary>
public sealed record PresentationDisclosure(string Id, string Summary, PresentationTextRole Role, int DetailsOffset)
{
    /// <summary>Gets whether the original header stays visible above a bracketed disclosure summary.</summary>
    public bool PreserveHeader { get; init; }

    /// <summary>Gets an optional interactive-only header when the original output has no lifecycle header.</summary>
    public PresentationTextSegment? Header { get; init; }
}

/// <summary>A brief host-authored notification accompanying ordinary output.</summary>
/// <param name="Text">Short terminal-safe summary.</param>
/// <param name="Role">Semantic severity used by the frontend's current theme.</param>
public sealed record PresentationNotification(string Text, PresentationTextRole Role);

/// <summary>Exact model source paired with its safe presentation copy.</summary>
/// <param name="RawSource">Authoritative raw model source.</param>
/// <param name="SafeSource">Control-neutralized presentation source.</param>
/// <param name="StartsAnswerBlock">Whether this item starts a visible answer block.</param>
public sealed record PresentationSourceItem(
    string RawSource,
    string SafeSource,
    bool StartsAnswerBlock) : PresentationItem;

/// <summary>Validated semantic Markdown retaining exact and safe source.</summary>
/// <param name="Document">Closed immutable Markdown document.</param>
/// <param name="RawSource">Authoritative raw model source.</param>
/// <param name="SafeSource">Control-neutralized presentation source.</param>
/// <param name="StartsAnswerBlock">Whether this item starts a visible answer block.</param>
public sealed record PresentationMarkdownItem(
    MarkdownDocument Document,
    string RawSource,
    string SafeSource,
    bool StartsAnswerBlock) : PresentationItem;

/// <summary>Capability-gated exact source for redirected output.</summary>
/// <param name="RawSource">Exact source.</param>
public sealed record PresentationRawSourceItem(string RawSource) : PresentationItem;

/// <summary>One immutable ordered presentation operation.</summary>
/// <param name="Items">Items in authoritative event order.</param>
public sealed record PresentationBatch(IReadOnlyList<PresentationItem> Items)
{
    /// <summary>Gets whether to discard all retained output at the destination before presenting and follow the latest exchange.</summary>
    public bool ReplaceOutput { get; init; }

    /// <summary>Gets the accepted child destination; null preserves MAIN compatibility.</summary>
    public Threadsmith.Interaction.Agents.AgentPresentationTarget? Target { get; init; }
}
