namespace Threadsmith.DotNet;

using Threadsmith.Core;

/// <content>Manual checkpoints use the existing edit-check owner, compiler queue and analyzer execution.</content>
public sealed partial class SemanticEngine
{
    /// <summary>Checks the entire loaded source scope without creating a source edit or model run.</summary>
    internal async Task<ValidationBaselineRecoveryResult> RecoverValidationBaselineAsync(
        SessionId sessionId,
        string repositoryPath,
        Func<Func<ValidationBaselineRecoveryResult>, ValidationBaselineRecoveryResult> publish,
        CancellationToken cancellationToken)
    {
        // Capture one current generation. Origins remain staged until all checks finish.
        cancellationToken.ThrowIfCancellationRequested();
        EditCandidate candidate;
        EditCandidate? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_solution is not { } solution || solution.ProjectIds.Count == 0)
            {
                return new(false, null, "Baseline recovery requires a loaded compiler workspace.");
            }

            if (solution.ProjectIds.Count > Math.Min(EditProjectCacheLimit, MaximumCompilerCachedProjects))
            {
                return new(false, null, "Baseline recovery was not accepted because the loaded project scope exceeds origin retention limits.");
            }

            var documents = solution.Projects.SelectMany(project => project.DocumentIds).ToHashSet();
            candidate = new(
                new EditAnalysisIdentity(sessionId, default, Guid.Empty),
                repositoryPath,
                solution,
                solution,
                [],
                documents,
                [.. solution.ProjectIds],
                false,
                new SourceEditAnalysis
                {
                    EffectId = Guid.Empty,
                    SourceGeneration = _solutionGeneration,
                    Pending = true,
                    ProjectsInScope = solution.ProjectIds.Count,
                    Omissions = ["Manual checkpoint checks cover loaded project and source document instances only. Earlier edits, unevaluated frameworks, build and test results are not validated."],
                },
                _editOptions.CandidateLifetimeMilliseconds,
                _analyzerTimeProvider,
                _engineLifetime.Token)
            {
                RecoverBaseline = true,
            };
            previous = _editCandidate;
            _editCandidate = candidate;
        }

        // Cancellation closes the same candidate lifetime as ordinary compiler and analyzer work.
        previous?.Cancel();
        await using var cancellation = cancellationToken.Register(candidate.Cancel);
        try
        {
            await RunEditChecksAsync(candidate, Timeout.InfiniteTimeSpan, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var result = publish(() => AcceptValidationBaseline(candidate, cancellationToken));
            return result.Analysis is null ? result with { Analysis = candidate.Result with { Obsolete = true } } : result;
        }
        finally
        {
            candidate.Cancel();
        }
    }

    private ValidationBaselineRecoveryResult AcceptValidationBaseline(EditCandidate candidate, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            // Acceptance is atomic with generation and cancellation checks, not with historical edit success.
            cancellationToken.ThrowIfCancellationRequested();
            var analysis = candidate.Result;
            var analyzers = analysis.Analyzers;
            var compilerComplete = analysis.CompilerCompletedSuccessfully && !analysis.CompilerCancelled
                && analysis.ReferenceClosureHealthy == true && analysis.ProjectsAnalyzed == candidate.Projects.Length
                && analysis.ProjectsOmitted == 0 && analysis.CurrentWarnings is not null;

            // A skipped check alone is not evidence: each document needs a successful discovery result.
            var analyzersComplete = !_editOptions.Analyzers.Enabled
                ? analyzers.Status == "disabled"
                : (analyzers.Status is "completed" or "skipped") && !analyzers.Truncated
                    && analyzers.DocumentsAnalyzed + analyzers.DocumentsWithoutApplicableAnalyzers == candidate.Documents.Count
                    && candidate.Documents.All(id => candidate.RecoveryBases.TryGetValue(id.ProjectId, out var basis)
                        && basis.AnalyzerInitial is not null && basis.AnalyzerInitialDocuments?.Contains(id) == true);
            var originsComplete = candidate.Projects.All(id => candidate.RecoveryBases.TryGetValue(id, out var basis)
                && basis.CompilerInitial is not null);
            if (!IsEditCandidateCurrent(candidate) || !candidate.ChecksFinished || analysis.Pending || analysis.Obsolete
                || !compilerComplete || !analyzersComplete || analysis.DiagnosticsTruncated || !originsComplete)
            {
                return new(false, analysis, "Baseline recovery was not accepted. Fresh checks were incomplete, cancelled, failed, superseded, or exceeded diagnostic retention limits. Current findings remain visible; build and tests are separate.");
            }

            // Replace accepted origin maps only after complete healthy checks. Do not mark an edit applied.
            _editDiagnosticBases.Clear();
            _compilerOriginOrder.Clear();
            foreach (var (projectId, basis) in candidate.RecoveryBases)
            {
                _editDiagnosticBases[projectId] = basis;
                _compilerOriginOrder.AddLast(projectId);
            }

            // Carry forward only edits made after this checkpoint, not the refresh's conservative scope.
            // Keep the history fence so later edits or graph resets cannot re-seed initial origins.
            _editedProjects.Clear();
            _editedDocumentPaths.Clear();
            _hasAppliedEdits = true;
            candidate.Result = analysis with
            {
                Revision = analysis.Revision + 1,
                ErrorComparisonAvailable = true,
                Diagnostics = analysis.Diagnostics.Select(diagnostic => diagnostic with { Origin = "initial" }).ToArray(),
            };
            return new(true, candidate.Result, "Accepted current compiler and enabled analyzer findings as a new validation checkpoint. Findings remain visible. This does not validate earlier edits or establish build or test success.");
        }
    }
}
