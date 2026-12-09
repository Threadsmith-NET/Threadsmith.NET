namespace Threadsmith.Interaction.Agents;

using System.Diagnostics.CodeAnalysis;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Markdown;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Models;

/// <summary>Serializes child lifecycle, transient text, and tool correlation independently of MAIN.</summary>
internal sealed class AgentWorkspaceProjection : IAsyncDisposable
{
    private readonly IInteractionSurface _surface;
    private readonly IAgentWorkspaceSurface _workspace;
    private readonly AgentDisplayStream? _display;
    private readonly SessionUsageProjection? _usage;
    private readonly ConfiguredModelCatalog? _models;
    private readonly AgentNameAllocator _names;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop;
    private readonly Dictionary<RunId, ChildState> _children = [];
    private readonly Dictionary<AgentPresentationTarget, long> _revisions = [];
    private readonly Dictionary<DelegationId, int> _accepted = [];
    private readonly Dictionary<AgentPresentationTarget, AgentPresentationSnapshot> _terminal = [];
    private readonly Queue<(DelegationId Id, int Generation)> _closed = [];
    private readonly HashSet<DelegationId> _closedIds = [];
    private readonly Dictionary<ToolInvocationId, ToolInvocationStarted> _tools = [];
    private readonly Dictionary<DelegationId, ToolInvocationId> _delegationTools = [];
    private readonly Dictionary<AgentPresentationTarget, PresentationTextSegment> _progress = [];
    private readonly bool _markdown;
    private readonly TuiResourceLimits _limits;
    private readonly bool _showOperationDurations;
    private readonly List<AgentDisplayText> _pendingDisplay = [];
    private SemanticCheckTranscript _checks = new();
    private SessionId _session;
    private Task _pump = Task.CompletedTask;

    /// <summary>Initializes a new instance of the <see cref="AgentWorkspaceProjection"/> class.</summary>
    internal AgentWorkspaceProjection(IInteractionSurface surface, AgentDisplayStream? display, SessionUsageProjection? usage, ConfiguredModelCatalog? models, AgentNameCatalog names, bool markdown, CancellationToken cancellationToken)
        : this(surface, display, usage, models, names, markdown, true, cancellationToken)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AgentWorkspaceProjection"/> class with the host duration preference.</summary>
    internal AgentWorkspaceProjection(IInteractionSurface surface, AgentDisplayStream? display, SessionUsageProjection? usage, ConfiguredModelCatalog? models, AgentNameCatalog names, bool markdown, bool showOperationDurations, CancellationToken cancellationToken)
        : this(surface, display, usage, models, names, markdown, showOperationDurations, new TuiResourceLimits(), cancellationToken)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AgentWorkspaceProjection"/> class.</summary>
    internal AgentWorkspaceProjection(IInteractionSurface surface, AgentDisplayStream? display, SessionUsageProjection? usage, ConfiguredModelCatalog? models, AgentNameCatalog names, bool markdown, bool showOperationDurations, TuiResourceLimits limits, CancellationToken cancellationToken)
    {
        _limits = limits;
        _limits.Validate();
        _surface = surface;
        _workspace = (IAgentWorkspaceSurface)surface;
        _display = display;
        _usage = usage;
        _models = models;
        _names = new AgentNameAllocator(names);
        _markdown = markdown;
        _showOperationDurations = showOperationDurations;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _display?.Attach();
    }

    /// <summary>Gets the number of retained active/recent delegation ownership records.</summary>
    internal int RetainedDelegationCount => _accepted.Count;

    /// <inheritdoc />
    [SuppressMessage("Usage", "VSTHRD003", Justification = "The owned pump is cancelled before its completion is joined.")]
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }

        _display?.Detach();
        _gate.Dispose();
        _stop.Dispose();
    }

    /// <summary>Replaces session ownership before accepting any subsequent output.</summary>
    internal async Task AttachAsync(SessionId session, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var child in _children.Values)
            {
                _names.Release(child.Snapshot.Target);
            }

            // Discard prior-session ownership and buffered output before attaching the new session.
            _children.Clear();
            _tools.Clear();
            _delegationTools.Clear();
            _progress.Clear();
            _revisions.Clear();
            _accepted.Clear();
            _terminal.Clear();
            _checks = new();
            _closed.Clear();
            _closedIds.Clear();
            _pendingDisplay.Clear();
            _session = session;
            await _workspace.AttachAgentSessionAsync(session, cancellationToken);
            if (_pump.IsCompleted)
            {
                _pump = PumpAsync(_stop.Token);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Routes exact child events before MAIN's semantic collector can see them.</summary>
    internal async Task<bool> ObserveAsync(IDomainEvent item, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (item.SessionId != _session)
            {
                return false;
            }

            if (item is DelegationCheckpointWritten checkpoint)
            {
                if (checkpoint.Phase == DelegationCheckpointPhase.Accepted)
                {
                    var previous = _accepted.GetValueOrDefault(checkpoint.DelegationId);
                    if (checkpoint.Generation > previous)
                    {
                        foreach (var child in _children.Values.Where(child => child.Snapshot.Target.DelegationId == checkpoint.DelegationId).ToArray())
                        {
                            var target = child.Snapshot.Target;
                            await ObserveLifecycleAsync(
                                new AgentRunLifecycleObserved(_session, checkpoint.OccurredAt, target.DelegationId, target.AssignmentId, target.RunId, child.Snapshot.Role, AgentRunStatus.Discarded, target.Generation, "Replaced by a newer generation", child.Snapshot.Revision + 1),
                                cancellationToken);
                        }

                        // Replace generation ownership only after retiring its existing child views.
                        ForgetTargets(checkpoint.DelegationId);
                        _accepted[checkpoint.DelegationId] = checkpoint.Generation;
                        _delegationTools.Remove(checkpoint.DelegationId);
                        if (checkpoint.ToolInvocationId is { } invocation)
                        {
                            _delegationTools[checkpoint.DelegationId] = invocation;
                        }

                        _closedIds.Remove(checkpoint.DelegationId);
                    }
                }

                if (checkpoint.Phase is DelegationCheckpointPhase.Completed or DelegationCheckpointPhase.Failed or DelegationCheckpointPhase.Cancelled
                    or DelegationCheckpointPhase.ResearchJoined or DelegationCheckpointPhase.ReviewsJoined or DelegationCheckpointPhase.WorkersFrozen
                    && _accepted.GetValueOrDefault(checkpoint.DelegationId) == checkpoint.Generation
                    && _closedIds.Add(checkpoint.DelegationId))
                {
                    _closed.Enqueue((checkpoint.DelegationId, checkpoint.Generation));
                }

                TrimClosed();
                return false;
            }

            if (item is AgentRunInstructionsObserved instructions)
            {
                await ObserveInstructionsAsync(instructions, cancellationToken);
                return true;
            }

            await DrainAsync(cancellationToken);
            if (item is AgentRunLifecycleObserved lifecycle)
            {
                await ObserveLifecycleAsync(lifecycle, cancellationToken);
                return true;
            }

            // Hold child activity until its instructions have been inserted into the transcript.
            var activityRun = item switch
            {
                ToolInvocationStarted start => start.RunId,
                ToolInvocationCompleted end => _tools.GetValueOrDefault(end.ToolInvocationId)?.RunId ?? end.RunId,
                SkillWorkflowCheckpointWritten skill => skill.RunId,
                SkillInvocationProgressObserved progress => progress.RunId,
                SemanticCheckStarted check => check.RunId,
                SemanticCheckCompleted check => check.RunId,
                _ => GetMutationRun(item),
            };
            if (activityRun is { } run && _children.TryGetValue(run, out var pendingChild) && !pendingChild.InstructionsInserted)
            {
                if (pendingChild.PendingActivity.Count < _limits.MaximumPendingAgentUpdates)
                {
                    if (item is ToolInvocationStarted start)
                    {
                        _tools[start.ToolInvocationId] = start;
                    }

                    pendingChild.PendingActivity.Add(item);
                }
                else
                {
                    pendingChild.OmittedActivity++;
                }

                return true;
            }

            return await ObserveActivityAsync(item, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Refreshes effective request/usage metadata without modifying session accounting.</summary>
    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await DrainAsync(cancellationToken);
            foreach (var child in _children.Values)
            {
                var snapshot = ProjectMetadata(child.Snapshot);
                if (snapshot != child.Snapshot)
                {
                    child.Snapshot = snapshot;
                    await _workspace.PresentAgentAsync(snapshot, cancellationToken);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Captures current progress for exactly one tool; completion releases its live correlation.</summary>
    internal async Task<IReadOnlyList<PresentationTextSegment>> GetToolProgressAsync(ToolInvocationId invocation, bool complete, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var delegations = _delegationTools.Where(pair => pair.Value == invocation).Select(pair => pair.Key).ToHashSet();
            var entries = _progress.Where(pair => delegations.Contains(pair.Key.DelegationId)).Select(pair => pair.Value).ToArray();
            if (complete)
            {
                foreach (var delegation in delegations)
                {
                    _delegationTools.Remove(delegation);
                }
            }

            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    private AgentPresentationSnapshot ProjectMetadata(AgentPresentationSnapshot snapshot, AgentTerminalRequestMetadata? terminalRequest = null)
    {
        var metadata = terminalRequest;
        if (metadata is null && _usage?.GetRequestStatus(_session, snapshot.Target.RunId) is { } request)
        {
            metadata = new AgentTerminalRequestMetadata(
                request.ProfileId, request.Reasoning.Value, request.ContextTokens, request.ContextLimit);
        }

        var profile = metadata is null ? null : _models?.Profiles.FirstOrDefault(profile => profile.Id == metadata.ProfileId);
        var reasoning = metadata is not null && ReasoningLevel.TryParse(metadata.Reasoning, out var level) ? level : default;
        return snapshot with
        {
            Model = metadata is null ? null : profile?.Name ?? "Model unavailable",
            ProviderName = profile?.ProviderName ?? profile?.Provider,
            Reasoning = reasoning,
            ContextTokens = metadata?.ContextTokens,
            ContextLimit = metadata?.ContextLimit,
            Usage = _usage?.GetOwnerSnapshot(_session, snapshot.Target.RunId),
        };
    }

    private static RunId? GetMutationRun(IDomainEvent item)
    {
        return item switch
        {
            MutationSetProposed proposed => proposed.RunId,
            MutationApplied applied => applied.RunId,
            MutationSetRolledBack rolledBack => rolledBack.RunId,
            ApprovalGranted granted => granted.RunId,

            // Completion also owns the fallback flush when approval publication was interrupted.
            RunCompleted completed => completed.RunId,
            _ => null,
        };
    }

    private async Task<bool> ObserveActivityAsync(IDomainEvent item, CancellationToken cancellationToken)
    {
        // Reuse MAIN's mutation projection for exact child ownership, diff styling and grouped results.
        if (GetMutationRun(item) is { } mutationRun)
        {
            return await ObserveMutationAsync(item, mutationRun, cancellationToken);
        }

        // Route compiler and analyzer events to the same child target as the disk receipt.
        if (item is SemanticCheckStarted or SemanticCheckCompleted)
        {
            var run = item is SemanticCheckStarted start ? start.RunId : ((SemanticCheckCompleted)item).RunId;
            _children.TryGetValue(run, out var checkOwner);
            var target = checkOwner?.Snapshot.Target ?? _terminal.Keys.FirstOrDefault(key => key.RunId == run);
            if (target is null)
            {
                return _usage?.IsChildRun(_session, run) == true;
            }

            // A retained stopped pane may receive a terminal result after its active state was released.
            if (checkOwner is not null)
            {
                await FlushAsync(checkOwner, cancellationToken);
            }

            var check = _checks.Project(item, _showOperationDurations, _limits);
            if ((checkOwner is not null || item is SemanticCheckCompleted) && check.Text is { } text)
            {
                var block = checkOwner?.BlockSpacing.BeforeBlock() + text;
                checkOwner?.BlockSpacing.Observe(block);
                var segments = new List<PresentationTextSegment>();
                InteractionEventSegments.Append(segments, item, block, _showOperationDurations);
                var result = new PresentationTextItem(segments)
                {
                    EditFeedback = check.Row,
                    Disclosure = InteractionEventSegments.CreateDisclosure(item, segments),
                };
                await _surface.PresentAsync(new PresentationBatch([result]) { Target = target }, cancellationToken);
            }

            return true;
        }

        // Project child skill and tool activity through their existing owners.
        var skillRun = item switch
        {
            SkillWorkflowCheckpointWritten skillCheckpoint => skillCheckpoint.RunId,
            SkillInvocationProgressObserved progress => progress.RunId,
            _ => null,
        };
        if (skillRun is { } owner && _children.TryGetValue(owner, out var skillChild))
        {
            if (skillChild.Operations.Observe(item))
            {
                skillChild.Snapshot = skillChild.Snapshot with { ToolActivities = skillChild.Operations.Activities };
                await _workspace.PresentAgentAsync(skillChild.Snapshot, cancellationToken);
            }

            return true;
        }

        if (item is ToolInvocationStarted started && _children.TryGetValue(started.RunId, out var startedChild))
        {
            _tools[started.ToolInvocationId] = started;
            await FlushAsync(startedChild, cancellationToken);
            startedChild.Operations.Observe(started);
            startedChild.Snapshot = startedChild.Snapshot with { ToolActivities = startedChild.Operations.Activities };
            await _workspace.PresentAgentAsync(startedChild.Snapshot, cancellationToken);
            return true;
        }

        if (item is ToolInvocationCompleted completed)
        {
            var matched = _tools.Remove(completed.ToolInvocationId, out var start);
            if (start is not null && _children.TryGetValue(start.RunId, out var child))
            {
                await FlushAsync(child, cancellationToken);
                var text = child.BlockSpacing.BeforeBlock()
                    + InteractionPresentationFormatter.FormatToolCompletion(start, completed, _showOperationDurations, out var endsWithPlaceholder, out var memorySummary, out var receiptRow, out var reusedAnalysis, maximumInspectionCharacters: _limits.MaximumToolInspectionCharacters, limits: _limits);
                child.BlockSpacing.Observe(text);
                var segments = new List<PresentationTextSegment>();
                InteractionEventSegments.Append(segments, completed, text, _showOperationDurations);
                var completionItem = new PresentationTextItem(segments)
                {
                    EditFeedback = receiptRow,
                    Disclosure = InteractionEventSegments.CreateDisclosure(completed, segments, memorySummary),
                    SourceDetail = InteractionEventSegments.GetSourceDetail(completed),
                    EndsWithToolDetailPlaceholder = endsWithPlaceholder,
                };
                await _surface.PresentAsync(new PresentationBatch([.. InteractionPresentationFormatter.GetPromotedChecks(reusedAnalysis, _limits), completionItem]) { Target = child.Snapshot.Target }, cancellationToken);
                child.Operations.Observe(completed);
                child.Snapshot = child.Snapshot with { ToolActivities = child.Operations.Activities };
                await _workspace.PresentAgentAsync(child.Snapshot, cancellationToken);
                return true;
            }

            return matched || (completed.RunId != default && _usage?.IsChildRun(_session, completed.RunId) == true);
        }

        return item is ToolInvocationStarted late && _usage?.IsChildRun(_session, late.RunId) == true;
    }

    private async Task<bool> ObserveMutationAsync(IDomainEvent item, RunId run, CancellationToken cancellationToken)
    {
        // A stopped or evicted child must never spill a delayed preview into MAIN.
        if (!_children.TryGetValue(run, out var owner))
        {
            return _terminal.Keys.Any(target => target.RunId == run)
                || _usage?.IsChildRun(_session, run) == true;
        }

        // Transfer visible text to the existing surface; retain only mutation correlation state here.
        await FlushAsync(owner, cancellationToken);
        if (owner.Mutations.Apply(item))
        {
            var text = owner.Mutations.DrainText();
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            var segments = new List<PresentationTextSegment>();
            InteractionEventSegments.Append(segments, item, text, _showOperationDurations);
            await _surface.PresentAsync(new PresentationBatch([new PresentationTextItem(segments)]) { Target = owner.Snapshot.Target }, cancellationToken);
        }

        return true;
    }

    private async Task ObserveInstructionsAsync(AgentRunInstructionsObserved instructions, CancellationToken cancellationToken)
    {
        var target = new AgentPresentationTarget(instructions.SessionId, instructions.DelegationId, instructions.AssignmentId, instructions.ChildRunId, instructions.Generation);
        if (!_accepted.TryGetValue(instructions.DelegationId, out var generation) || generation != instructions.Generation
            || !_children.TryGetValue(instructions.ChildRunId, out var child) || child.Snapshot.Target != target
            || child.InstructionsInserted)
        {
            return;
        }

        var assignmentOnly = instructions.Source == AgentInstructionSource.AssignmentOnly;
        var segments = new List<PresentationTextSegment>
        {
            new(assignmentOnly ? "Assignment instructions\n" : "Instructions\n", PresentationTextRole.Status),
        };
        if (assignmentOnly)
        {
            segments.Add(new("Model instructions were not prepared.\n", PresentationTextRole.Status));
        }

        foreach (var section in instructions.Sections)
        {
            segments.Add(new(TerminalControlEncoder.Encode(section.Label) + "\n", PresentationTextRole.Status));
            var safe = TerminalControlEncoder.Encode(section.Text.ReplaceLineEndings("\n"));
            segments.Add(new("> " + safe.Replace("\n", "\n> ", StringComparison.Ordinal) + "\n\n", PresentationTextRole.MarkdownQuote));
        }

        if (instructions.IsTruncated)
        {
            segments.Add(new("[Instruction display omitted content at the retention limit; model input is unchanged]\n\n", PresentationTextRole.Warning));
        }

        await _surface.PresentAsync(new PresentationBatch([new PresentationTextItem(segments)]) { Target = target }, cancellationToken);
        child.InstructionsInserted = true;
        child.BlockSpacing.Observe("\n\n");

        // Release buffered text and activity only after the instruction block is visible.
        await DrainAsync(cancellationToken);
        foreach (var activity in child.PendingActivity)
        {
            await ObserveActivityAsync(activity, cancellationToken);
        }

        child.PendingActivity.Clear();
        if (child.OmittedActivity > 0)
        {
            await _surface.PresentAsync(
                new PresentationBatch([new PresentationTextItem([
                    new($"[Child display queue omitted {child.OmittedActivity} activity updates; execution and accounting are unaffected]\n", PresentationTextRole.Warning),
                ])])
                { Target = target },
                cancellationToken);
            child.OmittedActivity = 0;
        }
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            await RefreshAsync(cancellationToken);
        }
    }

    private async Task ObserveLifecycleAsync(AgentRunLifecycleObserved lifecycle, CancellationToken cancellationToken)
    {
        var target = new AgentPresentationTarget(_session, lifecycle.DelegationId, lifecycle.AssignmentId, lifecycle.ChildRunId, lifecycle.Generation);
        if (_revisions.TryGetValue(target, out var revision) && lifecycle.Revision <= revision)
        {
            return;
        }

        if (!_accepted.TryGetValue(lifecycle.DelegationId, out var generation) || lifecycle.Generation != generation)
        {
            return;
        }

        // Admit the new revision, retaining terminal corrections without recreating active membership.
        _revisions[target] = lifecycle.Revision;
        var terminal = lifecycle.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Discarded;
        if (!_children.TryGetValue(lifecycle.ChildRunId, out var state))
        {
            if (terminal)
            {
                var terminalSnapshot = _terminal.GetValueOrDefault(target)
                    ?? new AgentPresentationSnapshot(target, _names.Allocate(target, lifecycle.Role), lifecycle.Role, lifecycle.Status, lifecycle.Revision);
                terminalSnapshot = terminalSnapshot with { AgentId = lifecycle.AgentId ?? terminalSnapshot.AgentId };
                _names.Release(target);
                _terminal[target] = lifecycle.TerminalRequest is null
                    ? terminalSnapshot with { State = lifecycle.Status, Revision = lifecycle.Revision }
                    : ProjectMetadata(terminalSnapshot with { State = lifecycle.Status, Revision = lifecycle.Revision }, lifecycle.TerminalRequest);
                await PresentOutcomeAsync(_terminal[target], lifecycle.Reason, revision > 0, cancellationToken);
                if (revision > 0)
                {
                    await _workspace.PresentAgentAsync(_terminal[target], cancellationToken);
                }

                return;
            }

            if (revision > 0 || _closedIds.Contains(lifecycle.DelegationId))
            {
                return;
            }

            var snapshot = new AgentPresentationSnapshot(target, _names.Allocate(target, lifecycle.Role), lifecycle.Role, lifecycle.Status, lifecycle.Revision)
            {
                AgentId = lifecycle.AgentId,
            };
            state = new ChildState(snapshot, _markdown, _limits, _showOperationDurations);
            _children.Add(lifecycle.ChildRunId, state);
            _usage?.RegisterChild(_session, lifecycle.ChildRunId);
        }
        else if (state.Snapshot.Target != target)
        {
            return;
        }

        // Flush terminal output and capture final metadata before releasing live child ownership.
        state.Snapshot = state.Snapshot with
        {
            State = lifecycle.Status,
            Revision = lifecycle.Revision,
            AgentId = lifecycle.AgentId ?? state.Snapshot.AgentId,
        };
        if (terminal)
        {
            // Complete the shared transcript before retirement can discard buffered applications.
            var completed = new RunCompleted(_session, lifecycle.OccurredAt, lifecycle.ChildRunId, lifecycle.Status == AgentRunStatus.Completed);
            await ObserveMutationAsync(completed, lifecycle.ChildRunId, cancellationToken);
            var outstanding = _checks.DescribeRunEnd(lifecycle.ChildRunId);
            if (outstanding.Count > 0)
            {
                await _surface.PresentAsync(new PresentationBatch(outstanding) { Target = target }, cancellationToken);
            }

            // Retire the pane after its final active check statuses have been delivered.
            state.Operations.Observe(completed);
            state.Snapshot = ProjectMetadata(state.Snapshot, lifecycle.TerminalRequest) with { ToolActivities = [] };
            _terminal[target] = state.Snapshot;
            await PresentOutcomeAsync(state.Snapshot, lifecycle.Reason, false, cancellationToken);
            _children.Remove(lifecycle.ChildRunId);
            _names.Release(target);
            foreach (var key in _tools.Where(pair => pair.Value.RunId == lifecycle.ChildRunId).Select(pair => pair.Key).ToArray())
            {
                _tools.Remove(key);
            }
        }

        if (!terminal)
        {
            await PresentOutcomeAsync(state.Snapshot, lifecycle.Reason, false, cancellationToken);
        }

        await _workspace.PresentAgentAsync(state.Snapshot, cancellationToken);
    }

    private Task PresentOutcomeAsync(AgentPresentationSnapshot snapshot, string reason, bool correction, CancellationToken cancellationToken)
    {
        var safe = TerminalControlEncoder.Encode(reason);
        safe = safe.Replace('\r', ' ').Replace('\n', ' ');
        safe = safe.Length > _limits.MaximumAgentProgressCharacters ? safe[..(_limits.MaximumAgentProgressCharacters - 1)] + "…" : safe;
        var role = snapshot.State switch
        {
            AgentRunStatus.Completed => PresentationTextRole.Success,
            AgentRunStatus.Failed or AgentRunStatus.Discarded => PresentationTextRole.Error,
            _ => PresentationTextRole.Status,
        };
        var entry = new PresentationTextSegment(
            $"{snapshot.Label}: {snapshot.State}{(safe.Length > 0 ? " — " + safe : string.Empty)}",
            role);
        var unchanged = _progress.GetValueOrDefault(snapshot.Target) == entry;
        _progress[snapshot.Target] = entry;
        if (_delegationTools.ContainsKey(snapshot.Target.DelegationId) || !snapshot.IsTerminal || unchanged)
        {
            return Task.CompletedTask;
        }

        var text = $"{(correction ? "Updated outcome: " : string.Empty)}{snapshot.Label}: {snapshot.State}{(safe.Length > 0 ? " — " + safe : string.Empty)}\n";
        return _surface.PresentAsync(new PresentationBatch([new PresentationTextItem([new(text, entry.Role)])]), cancellationToken);
    }

    private void ForgetTargets(DelegationId delegation)
    {
        foreach (var target in _revisions.Keys.Where(target => target.DelegationId == delegation).ToArray())
        {
            _revisions.Remove(target);
            _terminal.Remove(target);
            _checks.ForgetRun(target.RunId);
            _progress.Remove(target);
        }
    }

    private void TrimClosed()
    {
        var attempts = _closed.Count;
        while (_closed.Count > _limits.MaximumRetainedDelegations && attempts-- > 0)
        {
            var entry = _closed.Dequeue();
            var delegation = entry.Id;
            if (!_closedIds.Contains(delegation) || _accepted.GetValueOrDefault(delegation) != entry.Generation)
            {
                continue;
            }

            if (_children.Values.Any(child => child.Snapshot.Target.DelegationId == delegation))
            {
                _closed.Enqueue(entry);
                continue;
            }

            _closedIds.Remove(delegation);
            _accepted.Remove(delegation);
            _delegationTools.Remove(delegation);
            ForgetTargets(delegation);
        }
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        if (_display is null)
        {
            return;
        }

        var incoming = _pendingDisplay.Concat(_display.Drain(out var omitted)).ToArray();
        _pendingDisplay.Clear();
        foreach (var item in incoming)
        {
            if (item.SessionId != _session)
            {
                continue;
            }

            if (!_children.TryGetValue(item.RunId, out var child) || !child.InstructionsInserted)
            {
                if (child is not null || !_revisions.Keys.Any(target => target.RunId == item.RunId))
                {
                    if (_pendingDisplay.Count < _limits.MaximumPendingAgentUpdates)
                    {
                        _pendingDisplay.Add(item);
                    }
                    else
                    {
                        omitted++;
                    }
                }

                continue;
            }

            if (item.IsDiagnostic)
            {
                await FlushAsync(child, cancellationToken);
                await _surface.PresentAsync(
                    new PresentationBatch([new PresentationTextItem([
                        new($"{Environment.NewLine}{TerminalControlEncoder.Encode(item.Text)}{Environment.NewLine}", PresentationTextRole.Warning),
                    ])])
                    { Target = child.Snapshot.Target },
                    cancellationToken);
                continue;
            }

            if (item.IsReasoning)
            {
                if (_display.IncludeReasoningText)
                {
                    child.BlockSpacing.Observe(TerminalControlEncoder.Encode(item.Text));
                    await _surface.PresentAsync(
                        new PresentationBatch([new PresentationTextItem([
                        new(TerminalControlEncoder.Encode(item.Text), PresentationTextRole.Reasoning),
                    ])])
                        { Target = child.Snapshot.Target },
                        cancellationToken);
                }

                continue;
            }

            // Keep answer assembly separate across provider responses before applying incremental flush rules.
            if (item.ResponseId != default && child.ResponseId != item.ResponseId)
            {
                await FlushAsync(child, cancellationToken);
                child.InFence = false;
                child.ResponseId = item.ResponseId;
            }

            var immediate = child.Answer.Append(item.Text);
            child.BlockSpacing.Observe(item.Text);
            child.Characters += item.Text.Length;
            if (immediate is not null)
            {
                await _surface.PresentAsync(new PresentationBatch([immediate]) { Target = child.Snapshot.Target }, cancellationToken);
            }

            // Complete paragraphs appear while the provider is running. Fenced blocks stay together.
            foreach (var line in item.Text.Split('\n'))
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))
                {
                    child.InFence = !child.InFence;
                }
            }

            if (item.CompletesResponse || child.Characters >= 16384 || (!child.InFence && item.Text == "\n"))
            {
                await FlushAsync(child, cancellationToken);
            }
        }

        if (omitted > 0)
        {
            await _surface.PresentAsync(
                new PresentationBatch([new PresentationTextItem([
                new($"[Child display queue omitted {omitted} fragments; execution and accounting are unaffected]\n", PresentationTextRole.Warning),
            ])]),
                cancellationToken);
        }
    }

    private async Task FlushAsync(ChildState state, CancellationToken cancellationToken)
    {
        var output = state.Answer.Flush(cancellationToken);
        state.Characters = 0;
        if (output is not null)
        {
            await _surface.PresentAsync(new PresentationBatch([output]) { Target = state.Snapshot.Target }, cancellationToken);
        }
    }

    private sealed class ChildState
    {
        internal ChildState(AgentPresentationSnapshot snapshot, bool markdown, TuiResourceLimits limits, bool showDurations)
        {
            Snapshot = snapshot;
            Answer = new ModelAnswerCollector(markdown, limits: limits.Markdown);
            Operations = new InteractionOperationActivities(TimeProvider.System, showDurations);
            Mutations = new ConversationTranscript(string.Empty, showDurations, limits: limits, blockSpacing: BlockSpacing);
        }

        internal AgentPresentationSnapshot Snapshot { get; set; }

        internal bool InstructionsInserted { get; set; }

        internal List<IDomainEvent> PendingActivity { get; } = [];

        internal int OmittedActivity { get; set; }

        internal ModelAnswerCollector Answer { get; }

        internal PresentationBlockSpacing BlockSpacing { get; } = new();

        internal int Characters { get; set; }

        internal bool InFence { get; set; }

        internal Guid ResponseId { get; set; }

        internal InteractionOperationActivities Operations { get; }

        internal ConversationTranscript Mutations { get; }
    }
}
