namespace Threadsmith.DotNet;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <content>Optional analyzer work shares candidate identity, queue, retirement and feedback with compiler analysis.</content>
public sealed partial class SemanticEngine
{
    private readonly SemaphoreSlim _advisorySlots;
    private readonly TimeProvider _analyzerTimeProvider;
    private long _advisoryOperationsStarted;

    /// <summary>Admitted physical operations, including work abandoned by its caller.</summary>
    internal int ActiveAdvisoryOperations => AdvisoryCapacity - _advisorySlots.CurrentCount;

    private int AdvisoryCapacity => Math.Min(_editOptions.Analyzers.MaximumConcurrentOperations, Math.Max(1, _resourceLimits.CompilationWorkers - 1));

    /// <summary>Physical operation entries, used to verify coalescing independently of occupied permits.</summary>
    internal long GetAdvisoryOperationsStarted() => Interlocked.Read(ref _advisoryOperationsStarted);

    /// <summary>Retains useful exception detail without stack traces, secrets or unbounded aggregate output.</summary>
    internal static string CreateAnalyzerFailureReason(Exception exception, IOutputSanitizer? sanitizer, int maximumCharacters)
    {
        var cause = exception;
        for (var depth = 0; depth < 8 && cause.InnerException is { } inner; depth++)
        {
            cause = inner;
        }

        var detail = sanitizer is null
            ? "Analyzer execution failed; exception details were not retained because output sanitization is unavailable. Consult the host log."
            : sanitizer.Sanitize($"{cause.GetType().Name}: {cause.Message}");
        detail = string.Join(' ', detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return detail.Length > maximumCharacters ? detail[..(maximumCharacters - 1)] + "…" : detail;
    }

    /// <summary>Selects healthy document groups and retains the causes of omitted coverage.</summary>
    internal static (DocumentId[] Documents, SemanticReferenceFailure[] Failures) SelectAnalyzerDocuments(
        IEnumerable<DocumentId> documents, Func<ProjectId, SemanticReferenceFailure?> getFailure)
    {
        // Evaluate each owning project once, preserving the order of documents within each comparison group.
        var healthy = new List<DocumentId>();
        var failures = new List<SemanticReferenceFailure>();
        foreach (var group in documents.GroupBy(id => id.ProjectId))
        {
            if (getFailure(group.Key) is { } failure)
            {
                failures.Add(failure);
            }
            else
            {
                healthy.AddRange(group);
            }
        }

        // Return only causes for actual omissions in this document scope.
        return ([.. healthy], [.. failures]);
    }

    private async Task AnalyzeAutomaticEditAnalyzersAsync(EditCandidate candidate, Task compiler)
    {
        // Publish the phase and coverage before checking eligibility.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var checkId = SemanticCheckId.New();
        var phase = candidate.Phase;
        var checkName = candidate.RecoverBaseline ? SemanticCheckNames.RecoveryAnalyzers : SemanticCheckNames.EditAnalyzers;
        var outcome = SemanticCheckOutcome.Completed;
        var options = _editOptions.Analyzers;
        var execution = new EditAnalyzerExecution(this);
        var admitted = false;
        UpdateEditResult(candidate, result => result with
        {
            Analyzers = new() { Status = "pending", DocumentsInScope = candidate.Documents.Count },
        });
        try
        {
            await _events.PublishAsync(
                new SemanticCheckStarted(candidate.Command.SessionId, DateTimeOffset.UtcNow, candidate.Command.RunId, checkId, phase, checkName) { EffectId = candidate.RecoverBaseline ? null : candidate.Command.EffectId },
                CancellationToken.None);
            candidate.Token.ThrowIfCancellationRequested();
            if (candidate.Documents.Count == 0)
            {
                SetAnalyzerOmission(candidate, "skipped", _prompts.Get(PromptFileNames.ContextSourceEditAnalyzerSkipped));
                outcome = SemanticCheckOutcome.Skipped;
                return;
            }

            // Restrict execution to edited document owners with a usable reference closure.
            var (documents, failures) = SelectAnalyzerDocuments(candidate.Documents, id => GetReferenceFailure(candidate.Solution, id));
            if (documents.Length == 0)
            {
                var failure = failures[0];
                SetAnalyzerOmission(candidate, "unavailable", failure.Detail, failure.Detail);
                outcome = SemanticCheckOutcome.Degraded;
                return;
            }

            // Await admission outside the worker pool. Cancelled candidates leave no queued advisory waiter.
            await execution.WaitAsync(candidate.Token);
            admitted = true;
            var comparison = await AnalyzeAnalyzerCandidateCoreAsync(candidate.Base, candidate.Solution, documents, options, false, !candidate.RecoverBaseline, candidate, execution, candidate.Token);
            lock (_gate)
            {
                if (!IsEditCandidateCurrent(candidate))
                {
                    throw new OperationCanceledException(candidate.Token);
                }

                // Retain healthy results and disclose omitted document coverage.
                PublishAnalyzerComparison(candidate, comparison, documents, failures);
                if (failures.Length != 0)
                {
                    outcome = SemanticCheckOutcome.Degraded;
                }
            }
        }
        catch (OperationCanceledException) when (candidate.Token.IsCancellationRequested)
        {
            outcome = SemanticCheckOutcome.Cancelled;
            SetAnalyzerOmission(
                candidate,
                "cancelled",
                _prompts.Get(PromptFileNames.ContextSourceEditAnalyzerCancelled),
                "The edit analysis lifetime was cancelled or expired; a more specific cause was not captured.");
        }
        catch (OperationCanceledException)
        {
            outcome = SemanticCheckOutcome.Cancelled;
            SetAnalyzerOmission(
                candidate,
                "cancelled",
                _prompts.Get(PromptFileNames.ContextSourceEditAnalyzerCancelled),
                "The analyzer operation was cancelled without edit lifetime cancellation; a more specific cause was not captured.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Optional edit analyzer execution failed");
            outcome = SemanticCheckOutcome.Degraded;
            SetAnalyzerOmission(candidate, "failed", _prompts.Get(PromptFileNames.ContextSourceEditAnalyzerFailed), CreateAnalyzerFailureReason(exception, _outputSanitizer, _editOptions.MaximumDiagnosticMessageCharacters));
        }
        finally
        {
            // Release the analyzer slot as soon as its computation ends.
            var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (admitted)
            {
                execution.ReleaseUnusedAdmission();
            }

            try
            {
                // Publish the two concurrent computations in the order shown to the user.
#pragma warning disable VSTHRD003 // Both producer tasks belong to this candidate and release their slots before publication.
                await compiler;
#pragma warning restore VSTHRD003
                SourceEditAnalysis result;
                lock (_gate)
                {
                    result = candidate.Result with { Obsolete = candidate.Result.Obsolete || !IsEditCandidateCurrent(candidate) };
                }

                await _events.PublishAsync(
                    new SemanticCheckCompleted(
                        candidate.Command.SessionId,
                        DateTimeOffset.UtcNow,
                        candidate.Command.RunId,
                        checkId,
                        phase,
                        checkName,
                        outcome,
                        elapsed,
                        "Optional document analyzer work finished independently of compiler analysis; build and tests remain separate.")
                    { Analysis = result },
                    CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Advisory analyzer activity delivery failed");
            }
        }
    }

    private void SetAnalyzerOmission(EditCandidate candidate, string status, string omission, string? failureReason = null)
    {
        UpdateEditResult(
            candidate,
            result => result with
            {
                Analyzers = result.Analyzers with
                {
                    Status = status,
                    FailureReason = failureReason,
                    Omissions = [BoundEditText(omission, _editOptions.MaximumDiagnosticMessageCharacters)],
                },
            },
            terminal: true);
    }

    // Caller holds _gate; publish only complete, current comparison evidence into the existing revision stream.
    private void PublishAnalyzerComparison(EditCandidate candidate, EditAnalyzerComparison comparison, IReadOnlyList<DocumentId> documents, IReadOnlyCollection<SemanticReferenceFailure> failures)
    {
        var findings = new List<EditFinding>();

        // Preserve scoped failure details alongside findings from healthy document groups.
        var omissions = failures.Select(failure => failure.Detail).ToList();
        if (candidate.CommittedOnly)
        {
            omissions.Add(_prompts.Get(PromptFileNames.ContextSourceEditAnalyzerGraphReplacement));
        }

        var count = 0;
        var introduced = 0;
        var resolved = 0;
        var complete = failures.Count == 0;
        var comparisonAvailable = complete && !candidate.CommittedOnly;
        var truncated = false;
        var filtered = false;
        var documentsWithoutAnalyzers = 0;
        var groups = documents.GroupBy(id => id.ProjectId).ToArray();
        for (var index = 0; index < comparison.After.Count; index++)
        {
            var before = comparison.Before[index];
            var after = comparison.After[index];
            var comparable = !candidate.CommittedOnly && before.UnavailableIds.Count == 0 && after.UnavailableIds.Count == 0 && !before.Truncated && !after.Truncated;
            complete &= candidate.CommittedOnly ? after.UnavailableIds.Count == 0 && !after.Truncated : comparable;
            comparisonAvailable &= comparable;
            truncated |= after.Truncated;
            filtered |= before.OutputFiltered || after.OutputFiltered;
            count += after.ReportableCount ?? after.Diagnostics.Count;
            omissions.AddRange(after.Omissions);

            // Compare fingerprint multiplicities before attributing findings to retained initial coverage.
            var preceding = before.Diagnostics.GroupBy(AnalyzerFingerprint, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            var current = after.Diagnostics.GroupBy(AnalyzerFingerprint, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            introduced += current.Sum(pair => Math.Max(0, pair.Value - preceding.GetValueOrDefault(pair.Key)));
            resolved += preceding.Sum(pair => Math.Max(0, pair.Value - current.GetValueOrDefault(pair.Key)));
            var projectId = groups[index].Key;
            var basis = candidate.RecoverBaseline ? new EditProjectBasis() : GetEditProjectBasis(projectId);
            if (candidate.RecoverBaseline && comparable && current.Count <= MaximumCompilerCachedFindingsPerSlot)
            {
                // Publish staged origins only after both workers and all coverage checks succeed.
                var staged = candidate.RecoveryBases.GetValueOrDefault(projectId) ?? new();
                candidate.RecoveryBases[projectId] = staged with { AnalyzerInitial = current, AnalyzerInitialDocuments = [.. groups[index]] };
                if (after.Analyzers.Count == 0)
                {
                    documentsWithoutAnalyzers += groups[index].Count();
                }
            }

            var initial = basis.AnalyzerInitial;
            var initialDocuments = basis.AnalyzerInitialDocuments;
            var matchingInitialCoverage = initialDocuments?.SetEquals(groups[index]) == true;
            if ((initial is null || !matchingInitialCoverage) && candidate.AnalyzerInitialKnown && comparable)
            {
                initial = preceding;
                initialDocuments = [.. groups[index]];
                matchingInitialCoverage = true;
                _editDiagnosticBases[projectId] = basis with { AnalyzerInitial = initial, AnalyzerInitialDocuments = initialDocuments };
            }

            // Expanding the group does not erase initial evidence for already covered documents.
            // Newly covered documents cannot inherit a baseline captured after earlier applied edits.
            var initialPaths = initialDocuments?.Select(id => candidate.Solution.GetDocument(id)?.FilePath)
                .OfType<string>().ToHashSet(StringComparerForCurrentPlatform());
            var remainingInitial = initial?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            foreach (var finding in after.Diagnostics)
            {
                var fingerprint = AnalyzerFingerprint(finding);
                var initialKnown = initial is not null && (matchingInitialCoverage || initialPaths?.Contains(finding.Path) == true);
                var original = remainingInitial?.GetValueOrDefault(fingerprint) > 0;
                if (original && remainingInitial is not null)
                {
                    remainingInitial[fingerprint]--;
                }

                var severity = Enum.TryParse<Core.DiagnosticSeverity>(finding.Severity, out var parsed) ? parsed : Core.DiagnosticSeverity.Info;
                var file = string.IsNullOrEmpty(finding.Path) ? null : ToRepositoryRelativePath(candidate.RepositoryPath, Path.GetFullPath(finding.Path));
                var diagnostic = new SourceEditDiagnostic(
                    finding.Id,
                    BoundEditText(finding.Message, _editOptions.MaximumDiagnosticMessageCharacters),
                    file is null ? null : BoundEditText(file, _editOptions.MaximumDiagnosticPathCharacters),
                    finding.Line,
                    BoundEditText(after.Project, _editOptions.MaximumDiagnosticProjectCharacters),
                    "unknown",
                    !comparable || !initialKnown ? "unknown" : original ? "initial" : "introduced")
                {
                    Column = finding.Column,
                    Severity = severity,
                    Producer = "analyzer",
                    AnalyzerIdentity = BoundEditText(finding.Producer, _editOptions.MaximumDiagnosticMessageCharacters),
                };
                findings.Add(new(fingerprint, diagnostic, New: comparable && preceding.GetValueOrDefault(fingerprint) == 0));
            }
        }

        // Bound delivered findings separately from complete reportable counts and comparison availability.
        var retained = OrderEditFindings(findings).Take(EditDiagnosticRetentionLimit).Select(item => item.Diagnostic).ToArray();
        var status = failures.Count != 0 ? "partial" : comparison.After.All(project => project.Analyzers.Count == 0) ? "skipped" : complete ? "completed" : "partial";
        UpdateEditResult(candidate, result => result with
        {
            Analyzers = new()
            {
                Status = status,
                DocumentsInScope = candidate.Documents.Count,
                DocumentsAnalyzed = groups.Where((_, index) => comparison.After[index].Analyzers.Count > 0).Sum(group => group.Count()),
                DocumentsWithoutApplicableAnalyzers = documentsWithoutAnalyzers,
                ReportableFindings = count,
                Errors = comparison.After.Sum(project => project.ReportableErrors),
                Warnings = comparison.After.Sum(project => project.ReportableWarnings),
                Suggestions = comparison.After.Sum(project => project.ReportableSuggestions),
                NewFindings = comparisonAvailable ? introduced : null,
                ResolvedFindings = comparisonAvailable ? resolved : null,
                OutputFiltered = filtered,
                Truncated = truncated || count > retained.Length,
                Omissions = omissions.Distinct(StringComparer.Ordinal).Take(_editOptions.MaximumOmissions).Select(text => BoundEditText(text, _editOptions.MaximumDiagnosticMessageCharacters)).ToArray(),
            },
            Diagnostics = MergeEditDiagnostics(result.Diagnostics.Where(item => item.Producer != "analyzer"), retained),
        });
    }

    private static string AnalyzerFingerprint(EditAnalyzerFinding finding) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', finding.Producer, finding.Id, finding.Severity, finding.Path, finding.Message))));

    /// <summary>Shares the foreground capacity reservation across all optional compiler work.</summary>
    internal class AdvisoryExecution
    {
        private readonly SemanticEngine _owner;
        private int _admission;

        /// <summary>Initializes a new instance of the <see cref="AdvisoryExecution"/> class.</summary>
        public AdvisoryExecution(SemanticEngine owner)
        {
            _owner = owner;
        }

        /// <summary>Reserves optional capacity outside the worker queue.</summary>
        public Task WaitAsync(CancellationToken cancellationToken) => _owner._advisorySlots.WaitAsync(cancellationToken);

        /// <summary>Transfers the permit to a starting worker unless its caller already returned it.</summary>
        public bool TryBegin()
        {
            if (Interlocked.CompareExchange(ref _admission, 1, 0) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _owner._advisoryOperationsStarted);
            return true;
        }

        /// <summary>Returns an acquired permit only if no worker claimed it.</summary>
        public void ReleaseUnusedAdmission()
        {
            if (Interlocked.CompareExchange(ref _admission, 3, 0) == 0)
            {
                _owner._advisorySlots.Release();
            }
        }

        /// <summary>Returns a claimed permit after the physical task finishes.</summary>
        public void ActualCompletion(Task task)
        {
            // The handshake closes the race between caller cancellation and actual worker entry.
            // Once entered, the permit follows the entire physical task, including extension cleanup.
            _ = task.ContinueWith(
                _ =>
            {
                if (Interlocked.CompareExchange(ref _admission, 2, 1) == 1)
                {
                    _owner._advisorySlots.Release();
                }
            },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed class EditAnalyzerExecution : AdvisoryExecution
    {
        private readonly SemanticEngine _owner;

        public EditAnalyzerExecution(SemanticEngine owner)
            : base(owner)
        {
            _owner = owner;
        }

        public int MaximumRetainedDiagnostics => _owner.EditDiagnosticRetentionLimit;

        public bool IsExcluded(EditAnalyzerFinding finding) => _owner._diagnosticReporting.IsExcluded(finding.Id);

        public bool ShouldReport(EditAnalyzerFinding finding) => !finding.Suppressed && finding.Severity != "Hidden"
            && !IsExcluded(finding);
    }
}
