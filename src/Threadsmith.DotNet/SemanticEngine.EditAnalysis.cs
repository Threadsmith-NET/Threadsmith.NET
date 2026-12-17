namespace Threadsmith.DotNet;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Analyzes exact writer candidates through the existing compiler queue and promotes only verified inputs.</summary>
public sealed partial class SemanticEngine
{
    /// <summary>Optimization-only project admission bound; never narrows analysis scope.</summary>
    internal const int MaximumCompilerCachedProjects = 32;

    /// <summary>Optimization-only finding admission bound per slot; never truncates diagnostic output.</summary>
    internal const int MaximumCompilerCachedFindingsPerSlot = 1024;

    private static readonly string[] GraphReplacementOmissions =
    [
        "Graph replacement requires conservative evaluated-project coverage. Previous and initial error origins are unavailable across this replacement.",
        "Compiler diagnostics are advisory; unevaluated target frameworks, analyzers, build and tests remain separate.",
    ];

    private readonly Dictionary<ProjectId, EditProjectBasis> _editDiagnosticBases = [];
    private readonly LinkedList<ProjectId> _compilerOriginOrder = [];
    private readonly HashSet<ProjectId> _editedProjects = [];
    private readonly HashSet<string> _editedDocumentPaths = [with(StringComparerForCurrentPlatform())];
    private EditCandidate? _editCandidate;
    private long _editDiagnosticPasses;
    private long _editCandidatePromotions;
    private bool _hasAppliedEdits;

    /// <summary>Gets aggregate counters without retaining source or model payloads.</summary>
    internal (long DiagnosticPasses, long CandidatePromotions) EditAnalysisStatistics => (Interlocked.Read(ref _editDiagnosticPasses), Interlocked.Read(ref _editCandidatePromotions));

    /// <summary>Observes the syntax-to-project boundary for deterministic partial-analysis lifecycle verification.</summary>
    internal Func<SourceEditAnalysis, CancellationToken, Task>? EditSyntaxAnalysisObserver { get; init; }

    /// <summary>Observes completed project computation before the compiler operation's publication fence.</summary>
    internal Func<Guid, CancellationToken, Task>? EditProjectAnalysisObserver { get; init; }

    /// <summary>Observes distinct cached and staged compiler DTO retention at owned publication boundaries.</summary>
    internal Action<(int CachedProjects, int StagedProjects, int EvidenceSets, int Findings)>? EditCompilerRetentionObserver { get; init; }

    /// <summary>Observes bounded initial compiler fingerprint maps independently of optional slots.</summary>
    internal Action<(int CachedProjects, int StagedProjects, int Fingerprints)>? EditCompilerOriginRetentionObserver { get; init; }

    /// <summary>Captures the exact current writer candidate for explicitly requested scoped analyzer measurements.</summary>
    internal Solution CaptureEditCandidateSnapshot(Guid effectId)
    {
        lock (_gate)
        {
            if (_editCandidate is not { } candidate || candidate.Command.EffectId != effectId || !IsEditCandidateCurrent(candidate))
            {
                throw new InvalidOperationException("The edit candidate is no longer current.");
            }

            return candidate.Solution;
        }
    }

    /// <summary>Checks exact writer endpoints against the shared compiler input policy.</summary>
    internal bool HasSemanticInputs(string repositoryPath, MutationEffectSnapshot snapshot)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var relevant = false;
            foreach (var endpoint in snapshot.Endpoints)
            {
                var path = Path.GetFullPath(endpoint.RelativePath, repositoryPath);
                if (!IsPathWithinRoot(path, repositoryPath))
                {
                    // External YOLO endpoints belong to the writer, not this repository's compiler workspace.
                    continue;
                }

                relevant |= SemanticRefreshPathPolicy.Classify(repositoryPath, path, _refreshInventory) != SemanticInputKind.None;
            }

            return relevant;
        }
    }

    /// <summary>Admits exact candidate analysis with bounded immediate observation.</summary>
    internal async Task<SourceEditAnalysis?> AnalyzeCandidateAsync(
        ApplySourceEditCommand command,
        string repositoryPath,
        MutationEffectSnapshot snapshot,
        TimeSpan immediateAllowance,
        CancellationToken cancellationToken)
    {
        // Establish the current workspace and candidate identity.
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(immediateAllowance, TimeSpan.Zero);
        EditCandidate candidate;
        EditCandidate? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (!HasSemanticInputs(repositoryPath, snapshot))
            {
                return null;
            }

            var source = _solution;
            if (source is null)
            {
                // Preserve the loader cause for metadata-only workspaces and their skipped analyzer coverage.
                var failure = _projects.Select(project => project.ReferenceFailure).FirstOrDefault(item => item is not null);
                var reason = failure?.Detail ?? "No compiler-aware workspace is available.";
                return new SourceEditAnalysis
                {
                    EffectId = command.EffectId,
                    ReferenceFailure = failure,
                    ReferenceClosureHealthy = failure is null ? null : false,
                    Analyzers = _editOptions.Analyzers.Enabled ? new() { Status = "unavailable", FailureReason = reason } : new(),
                    Omissions = [reason],
                };
            }

            var replacement = source;
            var changed = new Dictionary<string, string>(StringComparerForCurrentPlatform());
            var owners = new HashSet<ProjectId>();
            var documents = new HashSet<DocumentId>();
            var syntaxOnly = new Dictionary<string, SourceText>(StringComparerForCurrentPlatform());
            var omissions = new List<string>
            {
                "Compiler diagnostics are advisory; analyzer execution and build/test validation are separate.",
                "Coverage includes evaluated project instances only; unevaluated target frameworks are omitted.",
            };
            var promotable = true;

            // The writer owns exact filename spelling and absence checks. Compiler inputs use
            // filesystem identity, so a case-only move contributes its surviving byte identity once.
            var semanticEndpoints = snapshot.Endpoints
                .Where(endpoint => IsPathWithinRoot(Path.GetFullPath(endpoint.RelativePath, repositoryPath), repositoryPath)
                    && SemanticRefreshPathPolicy.Classify(
                    repositoryPath,
                    Path.GetFullPath(endpoint.RelativePath, repositoryPath),
                    _refreshInventory) != SemanticInputKind.None)
                .GroupBy(endpoint => Path.GetFullPath(endpoint.RelativePath, repositoryPath), StringComparerForCurrentPlatform())
                .Select(group => group.FirstOrDefault(endpoint => endpoint.AfterSha256 is not null) ?? group.First())
                .ToArray();

            foreach (var endpoint in semanticEndpoints)
            {
                var path = Path.GetFullPath(endpoint.RelativePath, repositoryPath);
                if (!IsPathWithinRoot(path, repositoryPath))
                {
                    throw new UnauthorizedAccessException("Candidate source must remain inside its repository.");
                }

                var ids = source.GetDocumentIdsWithFilePath(path);
                if (!IsCSharpSourcePath(path) || endpoint.AfterSha256 is null)
                {
                    promotable = false;
                    omissions.Add(_prompts.Get(PromptFileNames.ContextSourceEditMembershipRefresh));
                    continue;
                }

                var bytes = endpoint.FinalBytes ?? throw new InvalidOperationException("Exact candidate bytes are unavailable.");
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(endpoint.AfterSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Candidate bytes do not match the writer receipt.");
                }

                using var stream = new MemoryStream(bytes, writable: false);
                var text = SourceText.From(stream, encoding: null, checksumAlgorithm: SourceHashAlgorithm.Sha256);
                if (ids.Length == 0)
                {
                    promotable = false;
                    syntaxOnly.Add(path, text);
                    omissions.Add(_prompts.Get(PromptFileNames.ContextSourceEditNewSourceParseOptions));
                    continue;
                }

                changed.Add(path, endpoint.AfterSha256);
                foreach (var id in ids)
                {
                    replacement = replacement.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                    owners.Add(id.ProjectId);
                    documents.Add(id);
                }
            }

            // Expand changed owners to dependent projects and carry bounded coverage from earlier edits.
            var (scope, projectsOmitted) = GetEditProjectScope(source, owners, omissions);
            if (_editOptions.Analyzers.Enabled)
            {
                // Recheck earlier applied documents against this final snapshot as well.
                documents.UnionWith(GetEditAnalyzerDocumentIds(source, _editedDocumentPaths)
                    .Where(id => scope.Contains(id.ProjectId)));
            }

            candidate = new(
                command,
                repositoryPath,
                source,
                replacement,
                changed,
                documents,
                scope,
                promotable,
                new SourceEditAnalysis
                {
                    EffectId = command.EffectId,
                    SourceGeneration = _solutionGeneration,
                    CandidateInputsComplete = promotable,
                    Pending = scope.Length > 0,
                    ProjectsInScope = scope.Length,
                    ProjectsOmitted = projectsOmitted,
                    Omissions = omissions.Distinct(StringComparer.Ordinal).Take(_editOptions.MaximumOmissions).ToArray(),
                },
                _editOptions.CandidateLifetimeMilliseconds,
                _analyzerTimeProvider,
                _engineLifetime.Token)
            {
                AnalyzerInitialKnown = !_hasAppliedEdits,
                PreviouslyEdited = [.. _editedProjects],
                SyntaxOnly = syntaxOnly,
                AppliedEndpoints = semanticEndpoints.ToDictionary(endpoint => Path.GetFullPath(endpoint.RelativePath, repositoryPath), endpoint => endpoint.AfterSha256, StringComparerForCurrentPlatform()),
            };
            previous = _editCandidate;
            _editCandidate = candidate;
        }

        // Start compiler and optional analyzer work after publishing candidate ownership and leaving the lock.
        previous?.Cancel();
        var observedCompletion = await RunEditChecksAsync(candidate, immediateAllowance, cancellationToken);

        lock (_gate)
        {
            // Close admission on the observed deadline or a generation change.
            if (!IsEditCandidateCurrent(candidate))
            {
                // Close admission on the observed deadline or a generation change.
                return candidate.Result with { Obsolete = true };
            }
            else if (observedCompletion)
            {
                // Close admission on the observed deadline or a generation change.
                return candidate.Result;
            }
            else
            {
                // Close admission on the observed deadline or a generation change.
                return candidate.Result with { Pending = true };
            }
        }
    }

    /// <summary>Observes the entire admitted phase against one deadline, including the zero-wait case.</summary>
    internal static async Task<bool> ObserveEditChecksAsync(Task compiler, Task analyzers, TimeSpan allowance, TimeProvider clock, CancellationToken cancellationToken)
    {
        // Join the actual phase tasks, including publication of their terminal events.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
#pragma warning disable VSTHRD003 // The caller owns both candidate tasks and supplies the observation deadline.
            await Task.WhenAll(compiler, analyzers).WaitAsync(allowance, clock, cancellationToken);
#pragma warning restore VSTHRD003
            return true;
        }
        catch (TimeoutException)
        {
            // The attempt is closed at expiry even if a worker finishes before the receipt is recorded.
            return false;
        }
    }

    /// <summary>Returns only the exact applied edit owner's latest bounded feedback.</summary>
    internal SourceEditAnalysis? GetLatestEditAnalysis(SessionId sessionId, RunId runId, Guid effectId)
    {
        // Match the committed owner before projecting any phase or generation state.
        lock (_gate)
        {
            return _editCandidate is { Applied: true } candidate && candidate.Command.SessionId == sessionId
                && candidate.Command.RunId == runId && candidate.Command.EffectId == effectId
                ? candidate.Result with
                {
                    // Final feedback must also wait for terminal event publication by both workers.
                    Pending = candidate.Result.Pending || !candidate.ChecksFinished,
                    Obsolete = candidate.Result.Obsolete || (!ReferenceEquals(_solution, candidate.Base) && !ReferenceEquals(_solution, candidate.Solution)),
                } : null;
        }
    }

    /// <summary>Records the independent authoritative disk outcome.</summary>
    internal void ConfirmEditApplied(Guid effectId)
    {
        IReadOnlyDictionary<string, string?>? verifiedInputs = null;
        long? verifiedGeneration = null;
        lock (_gate)
        {
            if (_editCandidate is { } candidate && candidate.Command.EffectId == effectId)
            {
                candidate.Applied = true;
                _hasAppliedEdits = true;
                _editedProjects.UnionWith(candidate.Projects);
                RememberAppliedAnalyzerDocuments(candidate);

                if (candidate.VerifiedGraphGeneration == _solutionGeneration)
                {
                    verifiedInputs = candidate.AppliedEndpoints;
                    verifiedGeneration = candidate.VerifiedGraphGeneration;
                }
            }
        }

        if (verifiedInputs is not null)
        {
            ContinueEditAfterGraphRefresh(verifiedInputs, effectId, verifiedGeneration);
        }
    }

    /// <summary>Retires a candidate without publishing source state.</summary>
    internal void DiscardEditCandidate(Guid effectId)
    {
        EditCandidate? discarded = null;
        lock (_gate)
        {
            if (_editCandidate is { } candidate && candidate.Command.EffectId == effectId)
            {
                discarded = candidate;
                _editCandidate = null;
            }
        }

        discarded?.Cancel();
    }

    /// <summary>Captures replacement authority without constructing scope or starting analysis.</summary>
    internal Action? CaptureEditAfterGraphRefreshContinuation(IReadOnlyDictionary<string, string?> verifiedInputs)
    {
        lock (_gate)
        {
            if (_editCandidate is not { } candidate)
            {
                return null;
            }

            var effectId = candidate.Command.EffectId;
            var generation = _solutionGeneration;
            return () => ContinueEditAfterGraphRefresh(verifiedInputs, effectId, generation);
        }
    }

    /// <summary>Continues advisory coverage after the refresh owner verifies a graph replacement and the applied endpoints.</summary>
    internal void ContinueEditAfterGraphRefresh(IReadOnlyDictionary<string, string?> verifiedInputs, Guid? expectedEffectId = null, long? expectedGeneration = null)
    {
        EditCandidate replacement;
        lock (_gate)
        {
            if (_editCandidate is not { } previous || _solution is null || !previous.Result.Obsolete
                || (expectedEffectId is { } expected && previous.Command.EffectId != expected)
                || (expectedGeneration is { } generation && generation != _solutionGeneration)
                || previous.AppliedEndpoints.Count == 0
                || previous.AppliedEndpoints.Any(endpoint => !verifiedInputs.TryGetValue(endpoint.Key, out var identity)
                    || !string.Equals(identity, endpoint.Value, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            previous.VerifiedGraphGeneration = _solutionGeneration;
            if (!previous.Applied)
            {
                return;
            }

            // Rebuild committed-only coverage from verified endpoints in the replacement graph.
            var documents = GetEditAnalyzerDocumentIds(_solution, previous.AppliedEndpoints.Keys).ToHashSet();
            var scoped = previous.ScopedProjectRefresh;
            var projectScoped = scoped?.Generation == _solutionGeneration;
            var omissions = GraphReplacementOmissions.Skip(projectScoped ? 1 : 0).ToList();
            var (projects, projectsOmitted) = scoped is not null && projectScoped
                ? GetEditProjectScope(_solution, documents.Select(id => id.ProjectId).Concat(scoped.ChangedProjects), omissions)
                : (_solution.ProjectIds.ToArray(), 0);
            documents.UnionWith(GetEditAnalyzerDocumentIds(_solution, _editedDocumentPaths)
                .Where(id => projects.Contains(id.ProjectId)));
            replacement = new(
                previous.Command,
                previous.RepositoryPath,
                _solution,
                _solution,
                [],
                documents,
                projects,
                false,
                new SourceEditAnalysis
                {
                    EffectId = previous.Command.EffectId,
                    SourceGeneration = previous.Result.SourceGeneration,
                    CommittedGeneration = _solutionGeneration,
                    Revision = previous.Result.Revision + 1,
                    Pending = true,
                    ProjectsInScope = projects.Length,
                    ProjectsOmitted = projectsOmitted,
                    Omissions = omissions.Take(_editOptions.MaximumOmissions).ToArray(),
                },
                _editOptions.CandidateLifetimeMilliseconds,
                _analyzerTimeProvider,
                _engineLifetime.Token)
            {
                Applied = true,
                CommittedOnly = true,
                AppliedEndpoints = previous.AppliedEndpoints,
                PreviouslyEdited = [.. projects],
            };
            _editCandidate = replacement;
            _editedProjects.UnionWith(projects);
            RememberAppliedAnalyzerDocuments(replacement);
        }

        _ = RunEditChecksAsync(replacement, Timeout.InfiniteTimeSpan, CancellationToken.None);
    }

    /// <summary>Resolves edited paths to source documents in the captured graph, excluding configuration and additional inputs.</summary>
    internal static IEnumerable<DocumentId> GetEditAnalyzerDocumentIds(Solution solution, IEnumerable<string> paths)
    {
        // Roslyn's path index also contains analyzer-config and additional documents, which have no source syntax tree.
        return paths.SelectMany(path => solution.GetDocumentIdsWithFilePath(path))
            .Where(id => solution.GetDocument(id) is not null);
    }

    private async Task<bool> RunEditChecksAsync(EditCandidate candidate, TimeSpan allowance, CancellationToken cancellationToken)
    {
        // Both workers share the phase owner and may run concurrently within that phase.
        var compiler = AnalyzeEditCandidateAsync(candidate);
        var analyzers = _editOptions.Analyzers.Enabled ? AnalyzeAutomaticEditAnalyzersAsync(candidate, compiler) : Task.CompletedTask;

        // Publish a terminal revision only after both workers finish delivering their events.
        if (!await ObserveEditChecksAsync(compiler, analyzers, allowance, _analyzerTimeProvider, cancellationToken))
        {
            return false;
        }

        lock (_gate)
        {
            candidate.ChecksFinished = true;
            candidate.Result = candidate.Result with { Revision = candidate.Result.Revision + 1 };
        }

        return true;
    }

    private (ProjectId[] Scope, int Omitted) GetEditProjectScope(Solution source, IEnumerable<ProjectId> owners, List<string> omissions)
    {
        var graph = source.GetProjectDependencyGraph();
        var distinctOwners = owners.ToHashSet();
        var affected = distinctOwners.Concat(distinctOwners.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject)).ToHashSet();
        var carried = _editedProjects.Where(id => source.GetProject(id) is not null && !affected.Contains(id)).ToArray();
        var carryLimit = Math.Max(0, EditProjectCacheLimit - affected.Count);
        var omitted = Math.Max(0, carried.Length - carryLimit);
        if (omitted > 0)
        {
            omissions.Add(_prompts.Render(
                PromptFileNames.ContextSourceEditOmittedProjectCoverage,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ProjectCount"] = omitted.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }));
        }

        return ([.. affected.Concat(carried.Take(carryLimit))], omitted);
    }

    private async Task AnalyzeEditCandidateAsync(EditCandidate candidate)
    {
        var started = Stopwatch.GetTimestamp();
        var checkId = SemanticCheckId.New();
        var outcome = SemanticCheckOutcome.Completed;
        var phase = candidate.Phase;
        var checkName = candidate.RecoverBaseline ? SemanticCheckNames.RecoveryCompiler : SemanticCheckNames.EditCompiler;
        try
        {
            await _events.PublishAsync(
                new SemanticCheckStarted(candidate.Command.SessionId, DateTimeOffset.UtcNow, candidate.Command.RunId, checkId, phase, checkName) { EffectId = candidate.RecoverBaseline ? null : candidate.Command.EffectId },
                candidate.Token);
            var syntax = await RunEditCompilerOperationAsync(candidate, async token =>
            {
                var findings = new List<EditFinding>();
                var documentsAnalyzed = 0;
                var filtered = false;
                var syntaxErrors = 0;
                var unassignedErrors = 0;
                foreach (var id in candidate.Documents)
                {
                    var document = candidate.Solution.GetDocument(id);
                    var tree = document is null ? null : await document.GetSyntaxTreeAsync(token);
                    if (tree is not null && document is not null)
                    {
                        documentsAnalyzed++;
                        var evidence = CollectEditFindings(tree.GetDiagnostics(token).Where(item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), document.Project.Name, "unknown", candidate.RepositoryPath);
                        syntaxErrors += evidence.Errors;
                        filtered |= evidence.Filtered;
                        findings.AddRange(evidence.Findings.Take(Math.Max(0, EditDiagnosticRetentionLimit - findings.Count)));
                    }
                }

                // Parse newly added source separately because no evaluated project owns its parse options yet.
                foreach (var (path, text) in candidate.SyntaxOnly)
                {
                    documentsAnalyzed++;
                    var tree = CSharpSyntaxTree.ParseText(text, path: path, cancellationToken: token);
                    var evidence = CollectEditFindings(tree.GetDiagnostics(token).Where(item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), "unassigned", "unknown", candidate.RepositoryPath);
                    syntaxErrors += evidence.Errors;
                    unassignedErrors += evidence.Errors;
                    filtered |= evidence.Filtered;
                    findings.AddRange(evidence.Findings.Take(Math.Max(0, EditDiagnosticRetentionLimit - findings.Count)).Select(item => item with { Unassigned = true }));
                }

                return (Findings: OrderEditFindings(findings).Take(EditDiagnosticRetentionLimit).ToArray(),
                    DocumentsAnalyzed: documentsAnalyzed, Errors: syntaxErrors, UnassignedErrors: unassignedErrors, Filtered: filtered);
            });
            UpdateEditResult(candidate, result => result with
            {
                SyntaxDocumentsAnalyzed = candidate.CommittedOnly ? null : syntax.DocumentsAnalyzed,
                SyntaxErrors = candidate.CommittedOnly ? null : syntax.Errors,
                VerifiedSyntaxErrors = candidate.CommittedOnly ? null : syntax.Errors - syntax.UnassignedErrors,
                Diagnostics = MergeEditDiagnostics(syntax.Findings.Select(item => item.Diagnostic), result.Diagnostics.Where(item => item.Producer == "analyzer")),
                CurrentErrors = syntax.Errors,
                OutputFiltered = syntax.Filtered,
            });
            if (EditSyntaxAnalysisObserver is { } observer)
            {
                await observer(candidate.Result, candidate.Token);
            }

            // Retain unassigned syntax errors while replacing owned-document syntax evidence with project diagnostics.
            var syntaxOnlyFindings = syntax.Findings.Where(item => item.Unassigned).ToArray();
            var compilerBases = new Queue<(ProjectId ProjectId, EditDiagnosticBasis Basis)>();
            var compilerOrigins = new Queue<(ProjectId ProjectId, Dictionary<string, int> Initial)>();
            var referenceFailures = new HashSet<SemanticReferenceFailure>();
            foreach (var projectId in candidate.Projects)
            {
                // Retain syntax evidence while omitting projects whose dependency closure failed.
                if (GetReferenceFailure(candidate.Solution, projectId) is { } failure)
                {
                    referenceFailures.Add(failure);
                    continue;
                }

                var result = await RunEditCompilerOperationAsync(candidate, async token =>
                {
                    var computed = await AnalyzeEditProjectAsync(candidate, projectId, token);
                    if (EditProjectAnalysisObserver is { } projectObserver)
                    {
                        await projectObserver(candidate.Command.EffectId, token);
                    }

                    return computed;
                });
                lock (_gate)
                {
                    if (!IsEditCandidateCurrent(candidate))
                    {
                        return;
                    }

                    // Oversized evidence is computed and reported normally, but is not retained for reuse.
                    // Partial results remain visible, but unsuccessful work cannot seed or evict evidence.
                    if (result.Basis is { } compiler
                        && compiler.Baseline.Evidence.Findings.Length <= MaximumCompilerCachedFindingsPerSlot
                        && compiler.Candidate.Evidence.Findings.Length <= MaximumCompilerCachedFindingsPerSlot)
                    {
                        if (compilerBases.Count >= Math.Min(EditProjectCacheLimit, MaximumCompilerCachedProjects))
                        {
                            compilerBases.Dequeue();
                        }

                        compilerBases.Enqueue((projectId, compiler));
                    }

                    // Keep complete origin maps independently of optional slots, but under the same
                    // finite project/fingerprint bounds. Partial maps would falsely label absent keys.
                    if (result.Initial is { } initial && initial.Count <= MaximumCompilerCachedFindingsPerSlot)
                    {
                        if (compilerOrigins.Count >= Math.Min(EditProjectCacheLimit, MaximumCompilerCachedProjects))
                        {
                            compilerOrigins.Dequeue();
                        }

                        compilerOrigins.Enqueue((projectId, initial));
                    }

                    ObserveEditCompilerOriginRetention(compilerOrigins.Select(item => item.Initial));
                    ObserveEditCompilerRetention(compilerBases.Select(item => item.Basis));
                    candidate.ProjectResults[projectId] = result with { Basis = null, Initial = null };

                    // Rebalance across projects so earlier warnings cannot displace later errors.
                    var retained = OrderEditFindings(candidate.ProjectResults.Values.SelectMany(item => item.Current))
                        .Take(Math.Max(0, EditDiagnosticRetentionLimit - syntaxOnlyFindings.Length)).ToHashSet(ReferenceEqualityComparer.Instance);
                    foreach (var key in candidate.ProjectResults.Keys.ToArray())
                    {
                        var entry = candidate.ProjectResults[key];
                        candidate.ProjectResults[key] = entry with { Current = [.. entry.Current.Where(retained.Contains)] };
                    }

                    var results = candidate.ProjectResults.Values.ToArray();
                    candidate.Result = candidate.Result with
                    {
                        Revision = candidate.Result.Revision + 1,
                        ProjectsAnalyzed = results.Length,
                        CurrentErrors = syntax.UnassignedErrors + results.Sum(item => item.Count),
                        FindingProjectionTruncated = syntaxOnlyFindings.Length + results.Sum(item => item.Current.Length) > EditDiagnosticReportLimit,
                        CurrentWarnings = results.Length == candidate.Projects.Length && candidate.SyntaxOnly.Count == 0 ? results.Sum(item => item.Warnings) : null,
                        OutputFiltered = syntax.Filtered || results.Any(item => item.Filtered),
                        FindingRetentionTruncated = results.Any(item => item.Truncated)
                            || syntax.UnassignedErrors + results.Sum(item => item.Count + item.Warnings) > syntaxOnlyFindings.Length + results.Sum(item => item.Current.Length),
                        NewErrors = results.Sum(item => item.New),
                        NewWarnings = results.Sum(item => item.NewWarnings),
                        ResolvedErrors = results.Sum(item => item.Resolved),
                        ErrorComparisonAvailable = candidate.SyntaxOnly.Count == 0 && results.Length == candidate.Projects.Length && results.All(item => item.ComparisonAvailable),
                        Diagnostics = MergeEditDiagnostics(OrderEditFindings(syntaxOnlyFindings.Concat(results.SelectMany(item => item.Current))).Select(item => item.Diagnostic), candidate.Result.Diagnostics.Where(item => item.Producer == "analyzer")),
                        Omissions = candidate.Result.Omissions.Concat(results.SelectMany(item => item.Omissions)).Distinct(StringComparer.Ordinal).Take(_editOptions.MaximumOmissions).ToArray(),
                    };
                }
            }

            lock (_gate)
            {
                if (!IsEditCandidateCurrent(candidate))
                {
                    return;
                }

                candidate.Token.ThrowIfCancellationRequested();

                // All scoped operations crossed their completion fences. Publish evidence and
                // success together; rejection retains baselines and exact promotion can reuse candidates.
                foreach (var (projectId, initial) in compilerOrigins)
                {
                    if (candidate.RecoverBaseline)
                    {
                        var staged = candidate.RecoveryBases.GetValueOrDefault(projectId) ?? new();
                        candidate.RecoveryBases[projectId] = staged with { CompilerInitial = initial };
                        continue;
                    }

                    var retainedBasis = GetEditProjectBasis(projectId);
                    _editDiagnosticBases[projectId] = retainedBasis with { CompilerInitial = initial };
                    _compilerOriginOrder.Remove(projectId);
                    _compilerOriginOrder.AddLast(projectId);
                }

                while (_compilerOriginOrder.Count > Math.Min(EditProjectCacheLimit, MaximumCompilerCachedProjects)
                    && _compilerOriginOrder.First is { Value: var oldest })
                {
                    _compilerOriginOrder.RemoveFirst();
                    if (_editDiagnosticBases.TryGetValue(oldest, out var basis))
                    {
                        var retained = basis with { CompilerInitial = null };
                        if (retained == new EditProjectBasis())
                        {
                            _editDiagnosticBases.Remove(oldest);
                        }
                        else
                        {
                            _editDiagnosticBases[oldest] = retained;
                        }
                    }
                }

                foreach (var (projectId, compiler) in compilerBases)
                {
                    if (candidate.RecoverBaseline)
                    {
                        continue;
                    }

                    if (!_editDiagnosticBases.TryGetValue(projectId, out var retainedBasis))
                    {
                        // Optional slots may use free capacity, but cannot displace retained origins.
                        if (_editDiagnosticBases.Count >= EditProjectCacheLimit)
                        {
                            continue;
                        }

                        retainedBasis = new();
                    }

                    _editDiagnosticBases[projectId] = retainedBasis with { Compiler = compiler };
                }

                // Keep the optimization finite even when report retention and carried scope are unlimited.
                // Strip only compiler slots: automatic analyzer evidence keeps its existing owner and policy.
                var cachedCompilerProjects = _editDiagnosticBases.Where(item => item.Value.Compiler is not null).Select(item => item.Key).ToArray();
                foreach (var projectId in cachedCompilerProjects.Take(Math.Max(0, cachedCompilerProjects.Length - MaximumCompilerCachedProjects)))
                {
                    var retainedBasis = _editDiagnosticBases[projectId] with { Compiler = null };
                    if (retainedBasis == new EditProjectBasis())
                    {
                        _editDiagnosticBases.Remove(projectId);
                    }
                    else
                    {
                        _editDiagnosticBases[projectId] = retainedBasis;
                    }
                }

                ObserveEditCompilerOriginRetention([]);
                ObserveEditCompilerRetention([]);
                if (referenceFailures.Count != 0)
                {
                    outcome = SemanticCheckOutcome.Degraded;
                }

                candidate.Result = candidate.Result with
                {
                    Revision = candidate.Result.Revision + 1,
                    Pending = false,
                    CompilerCompletedSuccessfully = referenceFailures.Count == 0,
                    ReferenceClosureHealthy = referenceFailures.Count == 0,
                    ReferenceFailure = referenceFailures.FirstOrDefault(),
                    Omissions = [.. referenceFailures.Select(item => item.Detail).Concat(candidate.Result.Omissions).Take(_editOptions.MaximumOmissions)],
                };
            }
        }
        catch (OperationCanceledException)
        {
            outcome = SemanticCheckOutcome.Cancelled;
            UpdateEditResult(candidate, result => result with { Pending = false, CompilerCancelled = true, Omissions = [.. result.Omissions, "Remaining advisory analysis was cancelled or exceeded its bounded lifetime."] }, terminal: true);
        }
        catch (Exception)
        {
            outcome = SemanticCheckOutcome.Degraded;
            UpdateEditResult(candidate, result => result with { Pending = false, Omissions = [.. result.Omissions, "Scoped compiler analysis is unavailable for the remaining coverage."] }, terminal: true);
        }
        finally
        {
            try
            {
                var completed = new SemanticCheckCompleted(
                    candidate.Command.SessionId,
                    DateTimeOffset.UtcNow,
                    candidate.Command.RunId,
                    checkId,
                    phase,
                    checkName,
                    outcome,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    "Compiler analysis finished; build and test validation remain separate.")
                {
                    Analysis = candidate.Result,
                };
                await _events.PublishAsync(completed, CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Advisory analysis activity delivery failed");
            }
        }
    }

    private async Task<T> RunEditCompilerOperationAsync<T>(
        EditCandidate candidate,
        Func<CancellationToken, Task<T>> operation,
        bool advisory = false,
        Action<Task>? actualCompletion = null,
        CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(candidate.Token, cancellationToken);
        while (true)
        {
            SemanticCompilationCoordinator preparation;
            Solution source;
            lock (_gate)
            {
                if (!IsEditCandidateCurrent(candidate))
                {
                    throw new OperationCanceledException(candidate.Token);
                }

                source = _solution ?? throw new InvalidOperationException("The semantic source is unavailable.");
                preparation = _preparation ?? throw new InvalidOperationException("The compiler queue is unavailable.");
            }

            Task<T>? retained = null;
            try
            {
                return await preparation.RunAsync(
                    async token =>
                {
                    try
                    {
                        return await RunNonCooperativeAsync(
                            operation,
                            sourceSolution: source,
                            retainActualOperation: task =>
                            {
                                retained = task;
                                actualCompletion?.Invoke(task);
                            },
                            retainedCandidateLifetime: lifetime.Token,
                            cancellationToken: token);
                    }
                    catch (SemanticOperationAbandonedException exception)
                    {
                        retained = (Task<T>)exception.Completion;
                        throw;
                    }
                },
                    advisory,
                    lifetime.Token);
            }
            catch (Exception) when (retained is not null)
            {
#pragma warning disable VSTHRD003 // The exact candidate owns this already-admitted compiler task across matching promotion.
                return await retained.WaitAsync(lifetime.Token);
#pragma warning restore VSTHRD003
            }
            catch (InvalidOperationException) when (!lifetime.IsCancellationRequested && preparation.IsStopped && ReferenceEquals(source, candidate.Base))
            {
#pragma warning disable VSTHRD003 // Refresh resolves this candidate's promotion fence; denial or supersession cancels its owner.
                await candidate.Promotion.Task.WaitAsync(lifetime.Token);
#pragma warning restore VSTHRD003
            }
        }
    }

    private async Task<EditProjectResult> AnalyzeEditProjectAsync(EditCandidate candidate, ProjectId id, CancellationToken token)
    {
        // Resolve the paired project instances or collect committed-only evidence.
        var baselineProject = candidate.Base.GetProject(id) ?? throw new InvalidOperationException("The baseline project is unavailable.");
        var project = candidate.Solution.GetProject(id) ?? throw new InvalidOperationException("The candidate project is unavailable.");
        if (candidate.RecoverBaseline)
        {
            // A manual checkpoint requires a fresh pass, not cached evidence from an earlier edit.
            var current = await GetEditProjectFindingsAsync(project, candidate.RepositoryPath, null, token);
            var currentVersion = await project.GetDependentVersionAsync(token);
            var slot = new EditCompilerSlot(currentVersion, current);
            return new(
                current.Findings,
                current.Errors,
                current.Warnings,
                0,
                0,
                !current.Truncated,
                current.Filtered,
                current.Truncated,
                [],
                new(slot, slot),
                current.Truncated ? null : CountEditFindings(current.Findings));
        }

        if (candidate.CommittedOnly)
        {
            var current = await GetEditProjectFindingsAsync(project, candidate.RepositoryPath, null, token);
            return new(current.Findings, current.Errors, current.Warnings, 0, 0, false, current.Filtered, current.Truncated, current.Truncated ? ["Reportable diagnostic retention is bounded; before/after comparison is unavailable."] : []);
        }

        // Retrieve versioned evidence for this project instance.
        var baselineVersion = await baselineProject.GetDependentVersionAsync(token);
        EditDiagnosticBasis? basis;
        Dictionary<string, int>? initial;
        lock (_gate)
        {
            var projectBasis = _editDiagnosticBases.GetValueOrDefault(id);
            basis = projectBasis?.Compiler;
            initial = projectBasis?.CompilerInitial;
        }

        // Reuse either cached slot only when its dependent version matches the requested snapshot.
        SemanticEngine.EditDiagnosticEvidence before;
        if (basis?.Baseline.Version == baselineVersion)
        {
            before = basis.Baseline.Evidence;
        }
        else if (basis?.Candidate.Version == baselineVersion)
        {
            before = basis.Candidate.Evidence;
        }
        else
        {
            before = await GetEditProjectFindingsAsync(baselineProject, candidate.RepositoryPath, null, token);
        }

        var version = await project.GetDependentVersionAsync(token);

        Threadsmith.DotNet.SemanticEngine.EditDiagnosticEvidence after;
        if (baselineVersion == version)
        {
            after = before;
        }
        else if (basis?.Baseline.Version == version)
        {
            after = basis.Baseline.Evidence;
        }
        else if (basis?.Candidate.Version == version)
        {
            after = basis.Candidate.Evidence;
        }
        else
        {
            after = await GetEditProjectFindingsAsync(project, candidate.RepositoryPath, before, token);
        }

        var beforeCounts = CountEditFindings(before.Findings.Where(item => item.Diagnostic.Severity == Core.DiagnosticSeverity.Error));
        var afterCounts = CountEditFindings(after.Findings.Where(item => item.Diagnostic.Severity == Core.DiagnosticSeverity.Error));
        initial ??= !candidate.PreviouslyEdited.Contains(id) && !before.Truncated ? CountEditFindings(before.Findings) : null;

        // Compare occurrence counts against both the initial and preceding snapshots.
        var remainingInitial = initial is null ? null : new Dictionary<string, int>(initial, StringComparer.Ordinal);
        var preceding = CountEditFindings(before.Findings);
        var projected = after.Findings.Select(finding =>
        {
            var knownInitial = remainingInitial is not null && remainingInitial.TryGetValue(finding.Fingerprint, out var count) && count > 0;
            if (knownInitial && remainingInitial is not null)
            {
                remainingInitial[finding.Fingerprint]--;
            }

            var unchanged = preceding.GetValueOrDefault(finding.Fingerprint) > 0;
            if (unchanged)
            {
                preceding[finding.Fingerprint]--;
            }

            if (knownInitial)
            {
                return finding with
                {
                    New = !unchanged && !before.Truncated,
                    Diagnostic = finding.Diagnostic with { Origin = initial is null ? "unknown" : "initial" },
                };
            }
            else
            {
                return finding with
                {
                    New = !unchanged && !before.Truncated,
                    Diagnostic = finding.Diagnostic with { Origin = initial is null ? "unknown" : "introduced" },
                };
            }
        }).ToArray();

        // Record evidence limits alongside the full counts used for admission.
        var omissions = new List<string>();
        if (after.Truncated || before.Truncated)
        {
            omissions.Add(_prompts.Get(PromptFileNames.ContextSourceEditCompilerRetentionBounded));
        }

        if (initial is null && candidate.PreviouslyEdited.Contains(id))
        {
            omissions.Add(_prompts.Get(PromptFileNames.ContextSourceEditCompilerOriginsUnavailable));
        }

        return new(
            projected,
            after.Errors,
            after.Warnings,
            afterCounts.Sum(pair => Math.Max(0, pair.Value - beforeCounts.GetValueOrDefault(pair.Key))),
            beforeCounts.Sum(pair => Math.Max(0, pair.Value - afterCounts.GetValueOrDefault(pair.Key))),
            !before.Truncated && !after.Truncated,
            before.Filtered || after.Filtered,
            after.Truncated,
            omissions,
            new(new(baselineVersion, before), new(version, after)),
            initial)
        { NewWarnings = projected.Count(item => item.New && item.Diagnostic.Severity == Core.DiagnosticSeverity.Warning) };
    }

    private async Task<EditDiagnosticEvidence> GetEditProjectFindingsAsync(Project project, string repositoryPath, EditDiagnosticEvidence? before, CancellationToken token)
    {
        var compilation = await project.GetCompilationAsync(token) ?? throw new InvalidOperationException("Compilation unavailable.");
        var framework = project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.TargetFramework", out var value)
            ? value : "unknown";
        var findings = CollectEditFindings(compilation.GetDiagnostics(token), project.Name, framework, repositoryPath, before);
        Interlocked.Increment(ref _editDiagnosticPasses);
        SemanticLoadMetrics.EditDiagnosticPasses.Add(1);
        return findings;
    }

    private EditDiagnosticEvidence CollectEditFindings(
        IEnumerable<Microsoft.CodeAnalysis.Diagnostic> diagnostics,
        string project,
        string framework,
        string repositoryPath,
        EditDiagnosticEvidence? before = null)
    {
        var retained = new List<EditFinding>();
        var errors = 0;
        var warnings = 0;
        var compilerErrors = 0;
        var filtered = false;
        var preceding = before is null ? null : CountEditFindings(before.Findings);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.IsSuppressed)
            {
                continue;
            }

            var severity = diagnostic.Severity switch
            {
                Microsoft.CodeAnalysis.DiagnosticSeverity.Error => Core.DiagnosticSeverity.Error,
                Microsoft.CodeAnalysis.DiagnosticSeverity.Warning => Core.DiagnosticSeverity.Warning,
                _ => Core.DiagnosticSeverity.Info,
            };
            compilerErrors += severity == Core.DiagnosticSeverity.Error ? 1 : 0;
            filtered |= _diagnosticReporting.IsExcluded(diagnostic.Id);
            if (!_diagnosticReporting.ShouldReport(diagnostic.Id, severity))
            {
                continue;
            }

            errors += severity == Core.DiagnosticSeverity.Error ? 1 : 0;
            warnings += severity == Core.DiagnosticSeverity.Warning ? 1 : 0;
            var path = diagnostic.Location.SourceTree?.FilePath;
            var file = path is null ? null : ToRepositoryRelativePath(repositoryPath, Path.GetFullPath(path));
            var message = diagnostic.GetMessage();
            var fingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('|', diagnostic.Id, severity, file, message))));
            var line = diagnostic.Location.IsInSource ? diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1 : (int?)null;
            var unchanged = preceding?.GetValueOrDefault(fingerprint) > 0;
            if (unchanged && preceding is not null)
            {
                preceding[fingerprint]--;
            }

            var diagnosticProjection = new SourceEditDiagnostic(
                diagnostic.Id,
                BoundEditText(message, _editOptions.MaximumDiagnosticMessageCharacters),
                file is null ? null : BoundEditText(file, _editOptions.MaximumDiagnosticPathCharacters),
                line,
                BoundEditText(project, _editOptions.MaximumDiagnosticProjectCharacters),
                BoundEditText(framework, _editOptions.MaximumDiagnosticFrameworkCharacters),
                "unknown")
            { Severity = severity, Column = diagnostic.Location.IsInSource ? diagnostic.Location.GetLineSpan().StartLinePosition.Character + 1 : null };
            var finding = new EditFinding(fingerprint, diagnosticProjection, New: !unchanged && before is { Truncated: false });

            if (_editOptions.MaximumRetainedDiagnostics == 0)
            {
                retained.Add(finding);
                continue;
            }

            // Honor an explicit retention limit, prioritizing errors and new warnings.
            var insert = retained.FindIndex(item => EditFindingPriority(item) > EditFindingPriority(finding));
            if (insert < 0)
            {
                insert = retained.Count;
            }

            if (insert < EditDiagnosticRetentionLimit)
            {
                retained.Insert(insert, finding);
                if (retained.Count > EditDiagnosticRetentionLimit)
                {
                    retained.RemoveAt(retained.Count - 1);
                }
            }
        }

        return new([.. retained], errors, warnings, compilerErrors, filtered, errors + warnings > retained.Count);
    }

    private static int EditFindingPriority(EditFinding finding)
    {
        return finding.Diagnostic.Severity == Core.DiagnosticSeverity.Error ? 0
        : finding.Diagnostic.Severity == Core.DiagnosticSeverity.Warning ? finding.New ? 1 : 2
        : finding.New ? 3 : 4;
    }

    private static IOrderedEnumerable<EditFinding> OrderEditFindings(IEnumerable<EditFinding> findings)
    {
        return findings.OrderBy(EditFindingPriority);
    }

    private int EditDiagnosticRetentionLimit => _editOptions.MaximumRetainedDiagnostics == 0 ? int.MaxValue : _editOptions.MaximumRetainedDiagnostics;

    private int EditDiagnosticReportLimit => _editOptions.MaximumReportedDiagnostics == 0 ? int.MaxValue : _editOptions.MaximumReportedDiagnostics;

    private int EditProjectCacheLimit => _editOptions.MaximumCachedProjects == 0 ? int.MaxValue : _editOptions.MaximumCachedProjects;

    private SourceEditDiagnostic[] MergeEditDiagnostics(IEnumerable<SourceEditDiagnostic> compiler, IEnumerable<SourceEditDiagnostic> analyzers)
    {
        return [
            .. compiler.Concat(analyzers).OrderBy(item => item.Severity == Core.DiagnosticSeverity.Error ? 0 : item.Severity == Core.DiagnosticSeverity.Warning ? 1 : 2)
            .ThenBy(item => item.Origin == "introduced" ? 0 : 1).Take(EditDiagnosticReportLimit),
        ];
    }

    private static string BoundEditText(string value, int maximum)
    {
        return value.Length > maximum ? value[..maximum] : value;
    }

    private static Dictionary<string, int> CountEditFindings(IEnumerable<EditFinding> findings)
    {
        return findings.GroupBy(item => item.Fingerprint, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    }

    private bool IsEditCandidateCurrent(EditCandidate candidate)
    {
        return ReferenceEquals(_editCandidate, candidate) && !candidate.Token.IsCancellationRequested
            && (ReferenceEquals(_solution, candidate.Base) || ReferenceEquals(_solution, candidate.Solution));
    }

    private void UpdateEditResult(EditCandidate candidate, Func<SourceEditAnalysis, SourceEditAnalysis> update, bool terminal = false)
    {
        lock (_gate)
        {
            // Terminal bookkeeping belongs to the terminating operation, even after retirement.
            // Diagnostic publication still requires the current candidate and source snapshot.
            if (terminal || (ReferenceEquals(_editCandidate, candidate) && (ReferenceEquals(_solution, candidate.Base) || ReferenceEquals(_solution, candidate.Solution))))
            {
                var updated = update(candidate.Result);
                candidate.Result = updated with
                {
                    Revision = candidate.Result.Revision + 1,
                    Omissions = updated.Omissions.Distinct(StringComparer.Ordinal).Take(_editOptions.MaximumOmissions).ToArray(),
                };
            }
        }
    }

    // Caller holds _gate and has established applied ownership, including newly evaluated files.
    private void RememberAppliedAnalyzerDocuments(EditCandidate candidate)
    {
        if (!_editOptions.Analyzers.Enabled)
        {
            return;
        }

        foreach (var id in candidate.Documents)
        {
            if (candidate.Solution.GetDocument(id)?.FilePath is { } path)
            {
                _editedDocumentPaths.Add(path);
            }
        }
    }

    private void ResetEditAnalysisInputs()
    {
        _editDiagnosticBases.Clear();
        _compilerOriginOrder.Clear();
        _editedProjects.Clear();
        if (_hasAppliedEdits && _solution is not null)
        {
            // A graph replacement cannot silently turn introduced errors into a new initial basis.
            _editedProjects.UnionWith(_solution.ProjectIds);
        }

        if (_editCandidate is { } candidate)
        {
            candidate.Result = candidate.Result with
            {
                Obsolete = true,
                Pending = false,
                Analyzers = candidate.Result.Analyzers.Status == "pending"
                    ? candidate.Result.Analyzers with { Status = "cancelled" }
                    : candidate.Result.Analyzers,
                Revision = candidate.Result.Revision + 1,
            };
            candidate.Cancel();
        }
    }

    // Callers hold _gate. Compiler and analyzer evidence share admission, eviction and reset ownership.
    private EditProjectBasis GetEditProjectBasis(ProjectId id)
    {
        if (_editDiagnosticBases.TryGetValue(id, out var basis))
        {
            return basis;
        }

        if (_editDiagnosticBases.Count >= EditProjectCacheLimit)
        {
            var oldest = _editDiagnosticBases.Keys.First();
            _editDiagnosticBases.Remove(oldest);
            _compilerOriginOrder.Remove(oldest);
        }

        return new();
    }

    // Caller holds _gate. No source, Roslyn objects or additional evidence survive this observation.
    private void ObserveEditCompilerRetention(IEnumerable<EditDiagnosticBasis> staged)
    {
        if (EditCompilerRetentionObserver is not { } observer)
        {
            return;
        }

        var cached = _editDiagnosticBases.Values.Select(item => item.Compiler).OfType<EditDiagnosticBasis>().ToArray();
        var pending = staged.ToArray();
        var evidence = cached.Concat(pending).SelectMany(item => new[] { item.Baseline.Evidence, item.Candidate.Evidence })
            .Distinct(ReferenceEqualityComparer.Instance).Cast<EditDiagnosticEvidence>().ToArray();
        observer((cached.Length, pending.Length, evidence.Length, evidence.Sum(item => item.Findings.Length)));
    }

    // Caller holds _gate. Observe map identity so reuse does not double-count fingerprint strings.
    private void ObserveEditCompilerOriginRetention(IEnumerable<Dictionary<string, int>> staged)
    {
        if (EditCompilerOriginRetentionObserver is not { } observer)
        {
            return;
        }

        var cached = _editDiagnosticBases.Values.Select(item => item.CompilerInitial).OfType<Dictionary<string, int>>().ToArray();
        var pending = staged.ToArray();
        var maps = cached.Concat(pending).Distinct(ReferenceEqualityComparer.Instance).Cast<Dictionary<string, int>>();
        observer((cached.Length, pending.Length, maps.Sum(item => item.Count)));
    }

    private sealed record EditFinding(string Fingerprint, SourceEditDiagnostic Diagnostic, bool Unassigned = false, bool New = false);

    // Raw compiler error evidence remains internal; advisory exclusions never redefine validation success.
    private sealed record EditDiagnosticEvidence(EditFinding[] Findings, int Errors, int Warnings, int CompilerErrors, bool Filtered, bool Truncated);

    private sealed record EditCompilerSlot(VersionStamp Version, EditDiagnosticEvidence Evidence);

    // Optional bounded DTO slots; initial origins belong to the project owner, not slot eviction.
    private sealed record EditDiagnosticBasis(EditCompilerSlot Baseline, EditCompilerSlot Candidate);

    private sealed record EditProjectBasis(
        EditDiagnosticBasis? Compiler = null,
        Dictionary<string, int>? CompilerInitial = null,
        EditAnalyzerBasis? AnalyzerBaseline = null,
        EditAnalyzerBasis? AnalyzerCandidate = null,
        Dictionary<string, int>? AnalyzerInitial = null,
        ImmutableHashSet<DocumentId>? AnalyzerInitialDocuments = null);

    private sealed record EditProjectResult(
        EditFinding[] Current,
        int Count,
        int Warnings,
        int New,
        int Resolved,
        bool ComparisonAvailable,
        bool Filtered,
        bool Truncated,
        IReadOnlyList<string> Omissions,
        EditDiagnosticBasis? Basis = null,
        Dictionary<string, int>? Initial = null)
    {
        public int NewWarnings { get; init; }
    }

    private sealed record EditAnalysisIdentity(SessionId SessionId, RunId RunId, Guid EffectId)
    {
        public static implicit operator EditAnalysisIdentity(ApplySourceEditCommand command) => new(command.SessionId, command.RunId, command.EffectId);
    }

    private sealed class EditCandidate
    {
        private readonly CancellationTokenSource _lifetime;
        private readonly CancellationTokenSource _deadline;
        private int _cancelled;

        public EditCandidate(
            EditAnalysisIdentity command,
            string repositoryPath,
            Solution baseline,
            Solution solution,
            Dictionary<string, string> endpoints,
            HashSet<DocumentId> documents,
            ProjectId[] projects,
            bool promotable,
            SourceEditAnalysis result,
            int lifetimeMilliseconds,
            TimeProvider timeProvider,
            CancellationToken engineLifetime)
        {
            Command = command;
            RepositoryPath = repositoryPath;
            Base = baseline;
            Solution = solution;
            Endpoints = endpoints;
            Documents = documents;
            Projects = projects;
            Promotable = promotable;
            Result = result;
            _deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(lifetimeMilliseconds), timeProvider);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(engineLifetime, _deadline.Token);
            Token = _lifetime.Token;
        }

        public EditAnalysisIdentity Command { get; }

        public bool RecoverBaseline { get; init; }

        public SemanticCheckPhase Phase => (RecoverBaseline, CommittedOnly) switch
        {
            (true, _) => SemanticCheckPhase.Baseline,
            (false, true) => SemanticCheckPhase.PostMutation,
            _ => SemanticCheckPhase.PreMutation,
        };

        public Dictionary<ProjectId, EditProjectBasis> RecoveryBases { get; } = [];

        public string RepositoryPath { get; }

        public Solution Base { get; }

        public Solution Solution { get; }

        public Dictionary<string, string> Endpoints { get; }

        public HashSet<DocumentId> Documents { get; }

        public Dictionary<string, SourceText> SyntaxOnly { get; init; } = [];

        public IReadOnlyDictionary<string, string?> AppliedEndpoints { get; init; } = new Dictionary<string, string?>();

        public bool CommittedOnly { get; init; }

        public bool AnalyzerInitialKnown { get; init; }

        public ScopedProjectRefresh? ScopedProjectRefresh { get; set; }

        public long? VerifiedGraphGeneration { get; set; }

        public ProjectId[] Projects { get; }

        public HashSet<ProjectId> PreviouslyEdited { get; init; } = [];

        public bool Promotable { get; }

        public bool Applied { get; set; }

        public SourceEditAnalysis Result { get; set; }

        public CancellationToken Token { get; }

        public bool ChecksFinished { get; set; }

        public TaskCompletionSource Promotion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Dictionary<ProjectId, EditProjectResult> ProjectResults { get; } = [];

        public void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                _ = _lifetime.CancelAsync().ContinueWith(
                    completed =>
                    {
                        _ = completed.Exception;
                        _lifetime.Dispose();
                        _deadline.Dispose();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }
}
