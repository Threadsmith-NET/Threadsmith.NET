namespace Threadsmith.Tools;

using Threadsmith.Core;

/// <summary>Bounded observations owned by one conversation run, captured before display projection.</summary>
internal sealed class ConversationReceiptChecks
{
    /// <summary>Maximum UTF-8 bytes retained for one historical evidence item.</summary>
    internal const int MaximumEvidenceBytes = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly List<ConversationCheckObservation> _checks = [];
    private readonly Dictionary<string, ReceiptEvidenceCapture> _evidence = new(StringComparer.Ordinal);
    private int _total;
    private int _evidenceBytes;

    /// <summary>Retains only the bounded model-visible result of an already observed check.</summary>
    internal void CaptureEvidence(ToolInvocationResult result, EvidenceId evidenceId, string repositoryPath, string content)
    {
        lock (_gate)
        {
            var id = result.ToolInvocationId.Value.ToString();
            content = result.RetainedEvidenceContent ?? content;
            if ((!_checks.Any(check => check.Invocation == id) && result.ToolId != "edit_source") || _evidence.ContainsKey(id)
                || content.Length > MaximumEvidenceBytes || result.Images.Count > 0)
            {
                return;
            }

            var bytes = System.Text.Encoding.UTF8.GetByteCount(content);
            if (bytes > MaximumEvidenceBytes)
            {
                return;
            }

            // Reclaim bounded evidence capacity without displacing a higher-priority retained check.
            var incomingPriority = GetEvidencePriority(id);
            while (_evidence.Count >= 8 || _evidenceBytes + bytes > 4 * 1024 * 1024)
            {
                var removable = _evidence.Keys.OrderBy(GetEvidencePriority).FirstOrDefault();
                if (removable is null || GetEvidencePriority(removable) > incomingPriority)
                {
                    return;
                }

                var removed = _evidence[removable];
                _evidence.Remove(removable);
                _evidenceBytes -= System.Text.Encoding.UTF8.GetByteCount(removed.Content);
            }

            _evidence.Add(id, new ReceiptEvidenceCapture(evidenceId, result.ToolInvocationId, RepositoryIdentity.Create(repositoryPath), result.ToolId, content, result.RetainedEvidenceContent is null && result.IsTruncated));
            _evidenceBytes += bytes;
        }
    }

    /// <summary>Returns retained observations in the receipt's consequential-check order.</summary>
    internal IReadOnlyList<ReceiptEvidenceCapture> EvidenceSnapshot()
    {
        lock (_gate)
        {
            return _checks.OrderBy(check => check.Succeeded).ThenByDescending(check => check.Started)
                .Where(check => _evidence.ContainsKey(check.Invocation)).Select(check => _evidence[check.Invocation])
                .Concat(_evidence.Where(pair => !_checks.Any(check => check.Invocation == pair.Key)).Select(pair => pair.Value)).ToArray();
        }
    }

    /// <summary>Whether a consequential check was attempted.</summary>
    internal bool HasObservations
    {
        get
        {
            lock (_gate)
            {
                return _total > 0 || _evidence.Count > 0;
            }
        }
    }

    /// <summary>Copies at most eight observations.</summary>
    internal (ConversationCheckObservation[] Checks, int Total) Snapshot(WorkspaceBaseline? finalBaseline)
    {
        lock (_gate)
        {
            return ([.. _checks.Select(check => check with { Applicability = check.Applicability == "Unknown" && check.Baseline is not null && finalBaseline is not null && check.Baseline != finalBaseline.CapturedAt ? "EarlierBaseline" : check.Applicability })], _total);
        }
    }

    /// <summary>Captures typed completion, cancellation, and infrastructure failure at the native adapter.</summary>
    internal static async Task<T> ObserveAsync<T>(ToolExecutionContext context, string toolId, string target, string arguments, Func<CancellationToken, Task<T>> execute, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var baseline = context.Invocation.ReceiptBaseline?.Invoke();
        T result;
        try
        {
            result = await execute(cancellationToken);
        }
        catch (Exception exception)
        {
            var timedOut = exception is OperationCanceledException && context.CallerCancellation is { IsCancellationRequested: false };
            Record(toolId + ":" + (timedOut ? "TimedOut" : exception is OperationCanceledException ? "Cancelled" : "Incomplete"), false, null, timedOut, false);
            throw;
        }

        // Record typed completion facts separately from cancellation and infrastructure failures.
        switch (result)
        {
            case ValidationToolResult validation:
                target = validation.EffectiveScope;
                arguments = string.Join(" ", validation.EffectiveArguments);
                Record(validation.Kind + ":" + (validation.Succeeded ? "Succeeded" : "Failed"), validation.Succeeded, null, validation.TimedOut, validation.IsTruncated, validation.Authority, exitCode: validation.ExitCode);
                break;
            case TargetedTestResult test:
                target = test.Test.ProjectPath;
                Record("TargetedTest:" + (test.Outcome == TestOutcome.Passed && test.Passed + test.Failed + test.Skipped == 0 ? "NoCountsRecorded" : test.Outcome.ToString()), test.Outcome == TestOutcome.Passed && test.Passed > 0 && !test.TimedOut, test.Passed + test.Failed + test.Skipped > 0 ? $"passed={test.Passed},failed={test.Failed},skipped={test.Skipped}" : null, test.TimedOut, test.IsTruncated, test.Authority, test.EffectiveFilter);
                break;
        }

        return result;

        void Record(string outcome, bool succeeded, string? counts, bool timedOut, bool truncated, ValidationAuthority authority = ValidationAuthority.Exploratory, string? filter = null, int? exitCode = null)
        {
            if (context.Invocation.IsChildAgent || context.Invocation.ReceiptChecks is not { } owner)
            {
                return;
            }

            // Oversized identifying values are unknown, never a clipped selector claiming a different scope.
            static string Bound(string value) => value.Length <= 256 ? value : "[omitted: overlong identity]";
            var observation = new ConversationCheckObservation(context.ToolInvocationId.Value.ToString(), Bound(context.Invocation.RepositoryPath), context.Invocation.WorkspaceId?.Value.ToString(), started, Bound(target), Bound(arguments), filter is null ? null : Bound(filter), outcome, authority.ToString(), OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Unknown", counts, timedOut, truncated, succeeded)
            {
                Baseline = baseline?.CapturedAt,
                Revision = baseline?.GitRevision,
                ExitCode = exitCode,
                SourceProof = baseline is null ? "Unknown" : "RecordedBaseline; external changes and built inputs unverified",
                Applicability = baseline is not null && context.Invocation.ReceiptBaseline?.Invoke()?.CapturedAt != baseline.CapturedAt ? "Indeterminate: baseline changed during check" : "Unknown",
            };
            lock (owner._gate)
            {
                if (owner._checks.Any(check => check.Invocation == observation.Invocation))
                {
                    return;
                }

                // Count every distinct attempt, evicting only successful observations when retention is full.
                owner._total++;
                if (owner._checks.Count == 8)
                {
                    var removable = owner._checks.FindIndex(check => check.Succeeded);
                    if (removable < 0)
                    {
                        return;
                    }

                    if (owner._evidence.Remove(owner._checks[removable].Invocation, out var removed))
                    {
                        owner._evidenceBytes -= System.Text.Encoding.UTF8.GetByteCount(removed.Content);
                    }

                    owner._checks.RemoveAt(removable);
                }

                owner._checks.Add(observation);
            }
        }
    }

    private int GetEvidencePriority(string invocation)
    {
        var check = _checks.FirstOrDefault(item => item.Invocation == invocation);
        return check is null ? 0 : check.Succeeded ? 1 : 2;
    }
}

/// <summary>Immutable historical check; workspace identity does not prove source or built-input equivalence.</summary>
internal sealed record ConversationCheckObservation(string Invocation, string Repository, string? Workspace, DateTimeOffset Started, string Target, string Arguments, string? Filter, string Result, string Authority, string Platform, string? Counts, bool TimedOut, bool OutputTruncated, bool Succeeded)
{
    /// <summary>Existing baseline identity at dispatch, without scanning its files.</summary>
    public DateTimeOffset? Baseline { get; init; }

    /// <summary>Revision observed by the baseline owner, not a proof of working tree equivalence.</summary>
    public string? Revision { get; init; }

    /// <summary>Typed process exit when available.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Limits of source identity captured at dispatch.</summary>
    public string SourceProof { get; init; } = "Unknown: external changes and built inputs unverified";

    /// <summary>Historical check applicability to final code.</summary>
    public string Applicability { get; init; } = "Unknown";
}
