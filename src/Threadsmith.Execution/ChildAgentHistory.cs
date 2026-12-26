namespace Threadsmith.Execution;

using System.Diagnostics;
using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Keeps exact child instructions and recent exchanges while replacing older exchanges atomically.</summary>
internal sealed class ChildAgentHistory
{
    private static readonly ActivitySource Activities = new("Threadsmith.Execution.ChildAgentCompaction");
    private readonly List<ActiveTurnContinuationGroup> _groups = [];
    private readonly List<ActiveTurnSourceReference> _archivedSources = [];
    private readonly ChildAgentCompactionOptions _options;
    private readonly IPromptLoader _prompts;
    private readonly ActiveTurnCompactionCandidateProfile? _compactionProfile;
    private ActiveTurnCompactionSummary? _summary;
    private ModelMessage? _summaryMessage;
    private ModelMessage? _indexMessage;
    private long _sequence;
    private int? _lastAttemptRound;
    private int? _lastActivationTokens;

    /// <summary>Initializes a new instance of the <see cref="ChildAgentHistory"/> class.</summary>
    public ChildAgentHistory(
        List<ModelMessage> messages,
        ChildAgentCompactionOptions options,
        IPromptLoader prompts,
        ActiveTurnCompactionCandidateProfile? compactionProfile = null)
    {
        Messages = messages;
        _options = options;
        _prompts = prompts;
        _compactionProfile = compactionProfile;
    }

    /// <summary>The active request messages, including the unchanged initial instructions.</summary>
    public List<ModelMessage> Messages { get; }

    /// <summary>Provider continuation invalidation generation.</summary>
    public long RewriteGeneration { get; private set; }

    /// <summary>Records an entire completed tool batch and its progress or correction message.</summary>
    public void RecordExchange(int start, int round, IReadOnlyList<EvidenceId> evidenceIds)
    {
        var messages = Messages.Skip(start).ToArray();
        RecordGroup(messages, round, evidenceIds);
    }

    /// <summary>Includes parent-observed evidence eligible for compaction before the child's first request.</summary>
    public void RecordInitialEvidence(IReadOnlyList<EvidenceId> evidenceIds)
    {
        // Record supplied evidence before the first model request.
        if (evidenceIds.Count > 0)
        {
            var message = Messages.Single(message => message.SectionId == "child-initial-evidence");
            RecordGroup([message], 0, evidenceIds);

            // Parent-observed evidence can be summarized before the child's first request.
            _groups[^1] = _groups[^1] with { WasDeliveredVerbatim = true };
        }
    }

    /// <summary>Marks complete exchanges as seen by the child model.</summary>
    public void MarkDelivered()
    {
        // Mark each complete group as delivered.
        for (var index = 0; index < _groups.Count; index++)
        {
            _groups[index] = _groups[index] with { WasDeliveredVerbatim = true };
        }
    }

    /// <summary>Prepare the ordinary request, replacing history and replay only for a smaller prepared request.</summary>
    public async Task<ModelStreamRequest> PrepareAsync(
        AgentAssignment assignment,
        AgentModelSelection model,
        ModelStreamRequest template,
        IModelProvider provider,
        IActiveTurnCompactor compactor,
        IActiveTurnCompactionAttemptObserver observer,
        CancellationToken cancellationToken)
    {
        // Prepare both histories from the same clean template so framing and replay are counted once.
        cancellationToken.ThrowIfCancellationRequested();
        var tools = ModelWireEstimator.EstimateTools(template.Tools, template.ToolTransportMode);

        // Prepare a candidate with its complete wire estimate.
        ModelStreamRequest Prepare(ModelStreamRequest candidate)
        {
            var estimate = ModelWireEstimator.Estimate(
                candidate.Messages, tools, 0, candidate.MaximumOutputTokens ?? model.OutputReserveTokens, candidate.ProviderInstructions);
            return ModelRequestPreparation.Prepare(provider, candidate with { WireEstimate = estimate });
        }

        // Reuse the prepared original for every no-op or rejected summary.
        var original = Prepare(template with { Messages = Messages.ToArray(), HistoryRewriteGeneration = RewriteGeneration });

        // Keep the original request when compaction is disabled.
        if (!_options.Enabled || !_options.Summary.Enabled)
        {
            return original;
        }

        // The selected profile and the provider's prepared output reserve must both fit.
        var round = template.ToolContinuationRound;
        var estimate = original.WireEstimate ?? throw new InvalidOperationException("The prepared child request has no capacity estimate.");
        var before = estimate.WireInputTokens;
        var capacity = model.ContextWindowTokens - Math.Max(model.OutputReserveTokens, estimate.OutputReserveTokens);
        var pressure = ActiveTurnPressure.AssessPrepared(
            _options.Summary,
            capacity,
            estimate,
            original.Messages,
            model.ModelId,
            _lastActivationTokens,
            retentionPressure: false,
            budgetPressure: false,
            child: _options);

        // Skip compaction without pressure or before the next allowed round.
        if (!pressure.UnderPressure
            || (!pressure.IsRequired && _lastAttemptRound is { } last && round - last < _options.MinimumRoundsBetweenAttempts))
        {
            return original;
        }

        // Protect undelivered exchanges and the configured recent window.
        var initialEvidenceOnly = _groups.Count == 1 && _groups[0].Messages.All(
            message => message.SectionId == "child-initial-evidence");
        var prefix = ActiveTurnCompactionCutSelector.SelectEligiblePrefix(
            _groups,
            _options.Summary,
            Math.Max(1, _options.RecentTokens),
            retainRecentGroup: !initialEvidenceOnly);

        // Require enough eligible content for a useful summary.
        if (prefix.Count == 0 || !pressure.CanSummarize(prefix, model.ModelId))
        {
            return original;
        }

        // Record an attempt only when there is eligible work for the compactor.
        _lastAttemptRound = round;
        using var activity = Activities.StartActivity("child.compact");
        activity?.SetTag("threadsmith.run.id", assignment.ChildRunId.Value.ToString("D"));
        activity?.SetTag("threadsmith.compaction.before_input_tokens", before);
        try
        {
            var task = ActiveTurnTaskContextProjector.Project(new TaskSpecification(assignment.Objective, []), _options.Summary);
            var request = new ActiveTurnCompactionRequest
            {
                RunId = assignment.ChildRunId,
                IncludeFileLists = false,
                ProfileId = model.ProfileId,
                CandidateProfile = _compactionProfile,
                WorkloadClass = template.WorkloadClass,
                ReasoningLevel = model.ReasoningLevel,
                ProviderInstructions = model.ProviderInstructions,
                ToolContinuationRound = round,
                FrozenContextIdentity = assignment.AssignmentId.Value.ToString("D"),
                TaskObjective = task.Objective,
                TaskObjectiveWasTruncated = task.ObjectiveWasTruncated,
                TaskContext = Messages.FirstOrDefault(message => message.SectionId == "child-assignment")?.GetModelVisibleContent(),
                AcceptanceIntent = task.AcceptanceIntent,
                PriorSummary = _summary,

                // The child index retains every ID. The generator needs only the sanitized exchanges,
                // not a redundant provenance inventory with independent metadata limits.
                EligiblePrefix = prefix.Select(group => group with { Sources = [] }).ToArray(),
                SelectionConstraints = new ModelSelectionConstraints { ContainsSensitiveData = true },
                ContainsSensitiveData = true,
                ProfileContextWindowTokens = model.ContextWindowTokens,
                ProfileOutputReserveTokens = Math.Min(_options.Summary.SummaryBudgetTokens, Math.Min(model.OutputReserveTokens, model.MaximumOutputTokens)),
                BeforeInputTokens = before,
                PressureTargetTokens = _options.TargetTokens,
            };
            var result = await compactor.CompactAsync(request, observer, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            activity?.SetTag("threadsmith.compaction.outcome", result.Outcome.ToString());

            // Keep the original request when no summary is available.
            if (result.Summary is not { } summary)
            {
                return original;
            }

            // Accept only a summary whose cumulative coverage matches the selected oldest exchanges.
            var selected = prefix.TakeWhile(group => group.Sequence <= summary.ThroughGroupSequence).ToArray();

            // Reject incomplete or inconsistent summary coverage.
            if (selected.Length == 0
                || !summary.CoveredGroupSequences.SequenceEqual(
                    (_summary?.CoveredGroupSequences ?? []).Concat(selected.Select(group => group.Sequence))))
            {
                return original;
            }

            // Retain evidence identities with the replacement summary.
            var sources = _archivedSources.Concat(selected.SelectMany(group => group.Sources)).Distinct().ToArray();
            var summaryMessage = ActiveTurnSummaryFormatter.CreateMessage(summary.Version, summary.Content, _prompts);

            // Initial evidence remains user context, including its summary and lookup index.
            // An assistant tail here would become invalid prefilling for providers using thinking.
            if (initialEvidenceOnly)
            {
                summaryMessage = summaryMessage with { Role = ModelMessageRole.User };
            }

            // Keep the evidence index beside the summary in the replacement history.
            var indexMessage = new ModelMessage
            {
                Role = summaryMessage.Role,
                SectionId = "child-evidence-index",
                Content =
                [
                    new ModelContentPart
                    {
                        Kind = ModelContentPartKind.Json,
                        Content = JsonSerializer.Serialize(new { archivedEvidenceIds = sources.Select(source => source.Id).Distinct() }),
                    },
                ],
            };

            // Remove the selected exchanges and any prior summary and index.
            var removed = new HashSet<ModelMessage>(selected.SelectMany(group => group.Messages), ReferenceEqualityComparer.Instance);

            // Remove the previous summary from active history.
            if (_summaryMessage is not null)
            {
                removed.Add(_summaryMessage);
            }

            // Remove the previous evidence index from active history.
            if (_indexMessage is not null)
            {
                removed.Add(_indexMessage);
            }

            // Insert the new summary once at the first removed exchange.
            var replacement = new List<ModelMessage>();
            var inserted = false;

            // Copy retained messages and insert the replacement at the cut.
            foreach (var message in Messages)
            {
                // Preserve messages outside the replaced prefix.
                if (!removed.Contains(message))
                {
                    replacement.Add(message);
                }

                // Insert the summary and index only once.
                else if (!inserted)
                {
                    replacement.Add(summaryMessage);
                    replacement.Add(indexMessage);
                    inserted = true;
                }
            }

            // Validate replay rebinding and total savings on an isolated replacement before activation.
            var rewritten = template with { Messages = replacement.ToArray(), HistoryRewriteGeneration = RewriteGeneration + 1 };
            using var replayProjection = original.TransientState is { HasResponses: true } replay
                ? replay.CreateHistoryRewrite(original, rewritten)
                : null;
            var prepared = Prepare(rewritten with { TransientState = replayProjection ?? original.TransientState });
            var after = prepared.WireEstimate?.WireInputTokens
                ?? throw new InvalidOperationException("The rewritten child request has no capacity estimate.");
            activity?.SetTag("threadsmith.compaction.after_input_tokens", after);
            var afterPressure = ModelWireEstimator.EstimatePressureInputTokens(after, prepared.Messages, model.ModelId);

            // Reject a rewrite that does not save enough capacity.
            if (!pressure.Accepts(before - after, afterPressure))
            {
                activity?.SetTag("threadsmith.compaction.outcome", "insufficient_savings");
                return original;
            }

            // Adopt the validated replay state and replacement messages only after savings admission succeeds.
            cancellationToken.ThrowIfCancellationRequested();

            // Adopt replay state only after the replacement is accepted.
            if (replayProjection is not null)
            {
                original.TransientState?.AdoptHistoryRewrite(replayProjection);
            }

            // Update active history and compaction state together.
            Messages.Clear();
            Messages.AddRange(replacement);
            _groups.RemoveRange(0, selected.Length);
            _archivedSources.Clear();
            _archivedSources.AddRange(sources);
            _summary = summary;
            _summaryMessage = summaryMessage;
            _indexMessage = indexMessage;
            _lastActivationTokens = afterPressure;
            RewriteGeneration++;
            activity?.SetTag("threadsmith.compaction.outcome", "activated");
            return prepared with { TransientState = original.TransientState };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Compaction is an optimization. Failed attempts leave every original message active.
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            return original;
        }
    }

    private void RecordGroup(IReadOnlyList<ModelMessage> messages, int round, IReadOnlyList<EvidenceId> evidenceIds)
    {
        // Give the exchange a stable sequence for summary coverage and evidence lookup.
        var sequence = ++_sequence;

        // Retain messages, evidence, and size as one complete exchange.
        _groups.Add(new ActiveTurnContinuationGroup
        {
            Sequence = sequence,
            CompletedModelRound = round,
            Messages = messages,
            Sources = evidenceIds.Select(id => new ActiveTurnSourceReference(
                ActiveTurnSourceKind.Evidence, id.Value.ToString("D"), sequence)).ToArray(),
            FilesRead = [],
            FilesChanged = [],
            EstimatedTokens = ModelWireEstimator.Estimate(messages, [], ToolTransportMode.Native, 0, 0).WireInputTokens,
            Sensitivity = ConversationSensitivity.Sensitive,
        });
    }
}
