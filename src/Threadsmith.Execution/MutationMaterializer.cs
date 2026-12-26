namespace Threadsmith.Execution;

using Threadsmith.Core;
using Threadsmith.Models;
using static Threadsmith.Execution.MutationInstructionException;

/// <summary>Materializes exact source anchors and candidate text through one shared implementation.</summary>
internal sealed class MutationMaterializer
{
    private readonly WorkspaceResourceLimits _workspaceLimits;
    private readonly IPromptLoader _prompts;
    private readonly IOutputSanitizer _sanitizer;
    private readonly IDomainEventStream _events;
    private readonly ISemanticMutationEngine? _semanticMutations;

    /// <summary>Initializes a new instance of the <see cref="MutationMaterializer"/> class.</summary>
    public MutationMaterializer(
        IPromptLoader prompts,
        IOutputSanitizer sanitizer,
        IDomainEventStream events,
        ISemanticMutationEngine? semanticMutations = null,
        WorkspaceResourceLimits? workspaceLimits = null)
    {
        // Validate dependencies before retaining materialization services and limits.
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(events);

        // Use one set of host services and resource limits for all operations.
        _prompts = prompts;
        _sanitizer = sanitizer;
        _events = events;
        _semanticMutations = semanticMutations;
        _workspaceLimits = workspaceLimits ?? new WorkspaceResourceLimits();
        _workspaceLimits.Validate();
    }

    /// <summary>Creates host-owned transaction instructions without a plan or a model request.</summary>
    public async Task<MutationSet> MaterializeAsync(
        MutationProposalSet instruction,
        SessionId sessionId,
        RunId runId,
        ITransactionalWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        var operations = await MaterializeOperationsAsync(instruction, sessionId, runId, workspace, cancellationToken);
        return await ResolveTextRangesAsync(operations, workspace, cancellationToken);
    }

    /// <summary>Expands semantic operations before endpoint capture and exact text-range resolution.</summary>
    public async Task<MutationSet> MaterializeOperationsAsync(
        MutationProposalSet instruction,
        SessionId sessionId,
        RunId runId,
        ITransactionalWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        // Validate the proposal before creating host-owned operation identities.
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(workspace);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateInstructions(instruction);

        // Expand semantic edits and check all resulting endpoints against workspace policy.
        var baseline = workspace.Baseline;
        var mutationSet = CreateHostOwnedMutationSet(
            instruction,
            sessionId,
            runId,
            baseline,
            RepositoryPathPolicy.GetPathComparer(workspace.Isolation.RepositoryPath),
            workspace.AllowsExternalEditPaths);
        ValidatePaths(mutationSet, workspace.AllowsExternalEditPaths);
        mutationSet = await ResolveSemanticRenameMutationsAsync(mutationSet, baseline, cancellationToken);
        ValidatePaths(mutationSet, workspace.AllowsExternalEditPaths);
        workspace.ValidateEditPaths(mutationSet.Mutations.SelectMany(mutation => mutation.DestinationRelativePath is null
            ? [mutation.RelativePath] : new[] { mutation.RelativePath, mutation.DestinationRelativePath }));
        return mutationSet;
    }

    /// <summary>Validates operation-specific arguments and resource limits before materialization.</summary>
    public void ValidateInstructions(MutationProposalSet instruction)
    {
        // Require a bounded proposal with a rationale.
        if (instruction is null
            || instruction.Mutations is null
            || instruction.Mutations.Count > _workspaceLimits.MaximumMutations
            || string.IsNullOrWhiteSpace(instruction.Rationale))
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.MutationSchemaMismatch,
                $"The mutation proposal requires a rationale and no more than {_workspaceLimits.MaximumMutations} operation-specific mutations.");
        }

        // Distinguish missing file content from other operation-specific fields.
        var missingContentText = instruction.Mutations.FirstOrDefault(change => change switch
        {
            CreateFileMutationProposal create => create.Content is not null && create.Content.Text is null,
            MoveFileMutationProposal move => move.Content is not null && move.Content.Text is null,
            _ => false,
        });

        // Report the operation that omitted required content text.
        if (missingContentText is not null)
        {
            var operationName = missingContentText is CreateFileMutationProposal
                ? "CreateFile"
                : "MoveFile";
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"{operationName} content.text is required.");
        }

        // Check the required fields for each supported operation.
        var hasInvalidChange = instruction.Mutations.Any(change => change switch
        {
            CreateFileMutationProposal create => string.IsNullOrWhiteSpace(create.RelativePath)
                || create.Content is null,
            DeleteFileMutationProposal delete => string.IsNullOrWhiteSpace(delete.RelativePath),
            ReplaceTextMutationProposal replace => string.IsNullOrWhiteSpace(replace.RelativePath)
                || replace.ExpectedText is null
                || replace.ReplacementText is null
                || replace.StartOffset is < 0,
            RenameSymbolMutationProposal rename => string.IsNullOrWhiteSpace(rename.RelativePath)
                || string.IsNullOrWhiteSpace(rename.RelatedSymbolId)
                || string.IsNullOrWhiteSpace(rename.ReplacementText),
            MoveFileMutationProposal move => string.IsNullOrWhiteSpace(move.RelativePath)
                || string.IsNullOrWhiteSpace(move.DestinationRelativePath),
            _ => true,
        });

        // Reject a batch with incomplete operation fields.
        if (hasInvalidChange)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                "A mutation operation omitted a required operation-specific field.");
        }
    }

    /// <summary>Rejects instructions that escape the repository unless current host policy admits external endpoints.</summary>
    public static void ValidatePaths(MutationSet mutationSet, bool allowExternalPaths = false)
    {
        // Skip repository confinement only when host policy allows external paths.
        ArgumentNullException.ThrowIfNull(mutationSet);

        // Skip confinement checks when policy permits external paths.
        if (allowExternalPaths || mutationSet.Mutations is null)
        {
            return;
        }

        // Check source, destination, and project paths before materialization.
        foreach (var mutation in mutationSet.Mutations)
        {
            // Ignore absent operations during path validation.
            if (mutation is null)
            {
                continue;
            }

            // Reject any endpoint or project path outside repository policy.
            if (IsMutationPathPolicyViolation(mutation.RelativePath)
                || IsMutationPathPolicyViolation(mutation.DestinationRelativePath)
                || IsMutationPathPolicyViolation(mutation.ProjectFilePath))
            {
                throw new MalformedModelOutputException(
                    "The mutation proposal violates repository path confinement.");
            }
        }
    }

    /// <summary>Normalizes a repository-relative source path.</summary>
    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path.Replace('\\', '/');
    }

    /// <summary>Uses one endpoint key for authority checks, baseline capture, and materialization.</summary>
    public static string NormalizeEndpoint(string repositoryPath, string path, bool allowExternalPaths)
    {
        // Resolve external endpoints to the same repository-relative key used by the writer.
        var normalized = NormalizePath(path);

        // Normalize allowed external paths with the writer's endpoint key.
        if (allowExternalPaths)
        {
            return NormalizePath(Path.GetRelativePath(repositoryPath, Path.GetFullPath(normalized, repositoryPath)));
        }

        // Remove redundant separators and dot aliases without resolving prohibited parent or rooted paths.
        if ((!normalized.Contains("./", StringComparison.Ordinal) && !normalized.Contains("//", StringComparison.Ordinal))
            || IsMutationPathPolicyViolation(normalized) || normalized.EndsWith('/') || normalized.EndsWith("/.", StringComparison.Ordinal))
        {
            return normalized;
        }

        return string.Join('/', normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));
    }

    /// <summary>Resolves unique exact anchors against the captured source in operation order.</summary>
    public async Task<MutationSet> ResolveTextRangesAsync(
        MutationSet proposal,
        ITransactionalWorkspace workspace,
        CancellationToken cancellationToken)
    {
        // Track only endpoint states needed by this ordered batch.
        var currentByPath = new Dictionary<string, string?>(RepositoryPathPolicy.GetPathComparer(workspace.Isolation.RepositoryPath));
        var resolved = new List<Mutation>(proposal.Mutations.Count);

        // Resolve each operation against the endpoint state left by earlier operations in this batch.
        foreach (var mutation in proposal.Mutations)
        {
            var path = NormalizePath(mutation.RelativePath);
            var touchedEarlier = currentByPath.TryGetValue(path, out var current);

            // Read baseline text only for an endpoint not yet used in this batch.
            if (!touchedEarlier)
            {
                current = await workspace.ReadBaselineTextAsync(path, cancellationToken);
            }

            // A creation requires an absent endpoint.
            if (mutation.Type == MutationType.CreateFile)
            {
                // Reject creation when the endpoint already has content.
                if (current is not null)
                {
                    throw new InvalidOperationException($"File '{path}' already exists.");
                }

                currentByPath[path] = mutation.Content?.Text ?? mutation.ReplacementText;
                resolved.Add(mutation);
                continue;
            }

            // Every remaining operation requires source text at this point in the batch.
            if (current is null)
            {
                var missingState = touchedEarlier
                    ? "is absent after earlier operations in this batch."
                    : "was not present in the immutable baseline.";
                throw CreateRepairableMutationFailure(
                    MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                    $"Operation {resolved.Count + 1} ({mutation.Type}) target '{path}' {missingState} No changes from this batch were applied.");
            }

            // Apply whole-file lifecycle changes to the tracked endpoint state.
            if (mutation.Type is MutationType.DeleteFile or MutationType.MoveFile)
            {
                currentByPath[path] = null;

                // Carry moved content to its destination endpoint.
                if (mutation.DestinationRelativePath is { } destination)
                {
                    currentByPath[NormalizePath(destination)] = mutation.Content?.Text ?? current;
                }

                resolved.Add(mutation);
                continue;
            }

            // Resolve the exact replacement against text left by preceding operations.
            var resolvedMutation = ResolveReplacement(path, current, mutation);

            current = string.Concat(
                current.AsSpan(0, resolvedMutation.StartOffset),
                resolvedMutation.ReplacementText,
                current.AsSpan(resolvedMutation.StartOffset + resolvedMutation.Length));
            currentByPath[path] = current;
            resolved.Add(resolvedMutation);
        }

        return proposal with { Mutations = resolved };
    }

    private Mutation ResolveReplacement(string path, string current, Mutation mutation)
    {
        // Use an explicit exact range when it still matches the current text.
        var expected = mutation.ExpectedText
            ?? throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"ReplaceText target '{path}' requires exact expectedText.");
        var exactRange = mutation.StartOffset >= 0
            && mutation.Length >= 0
            && mutation.StartOffset <= current.Length - mutation.Length
            && mutation.Length == expected.Length
            && current.AsSpan(mutation.StartOffset, mutation.Length).SequenceEqual(expected);

        // Keep an explicit range that still matches the expected text.
        if (exactRange)
        {
            return mutation;
        }

        // An insertion has no searchable anchor and must have an exact offset.
        if (expected.Length == 0)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"ReplaceText insertion in '{path}' requires the exact offset.");
        }

        // Search exact text first, then allow logical line-ending matches.
        var searchText = current;
        var searchExpected = expected;
        var firstMatch = searchText.IndexOf(searchExpected, StringComparison.Ordinal);
        var normalizeEndings = firstMatch < 0;

        // Retry unmatched anchors with normalized line breaks.
        if (normalizeEndings)
        {
            // Match logical line breaks even in mixed-ending files. Original
            // UTF-16 offsets and bytes remain authoritative for staging.
            searchText = NormalizeLineEndings(current, "\n");
            searchExpected = NormalizeLineEndings(expected, "\n");
            firstMatch = searchText.IndexOf(searchExpected, StringComparison.Ordinal);
        }

        // Reject absent or ambiguous anchors before resolving the replacement range.
        var replacement = mutation.ReplacementText;

        // Reject anchors that are absent after both searches.
        if (firstMatch < 0)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"ReplaceText expectedText was not found in '{path}'.");
        }

        // Require one unique anchor before selecting its range.
        if (searchText.IndexOf(searchExpected, firstMatch + 1, StringComparison.Ordinal) >= 0)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                _prompts.Render(
                    PromptFileNames.CorrectionMutationReplaceTextAmbiguousExpectedText,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RelativePath"] = path,
                    }));
        }

        // Translate a logical-line match back to exact original offsets and local line endings.
        if (normalizeEndings)
        {
            var originalStart = MapNormalizedOffset(current, firstMatch);
            var originalEnd = MapNormalizedOffset(current, firstMatch + searchExpected.Length);
            expected = current[originalStart..originalEnd];
            firstMatch = originalStart;

            // Preserve local line endings in replacement text.
            if (GetFirstLineEnding(expected) is { } lineEnding)
            {
                replacement = NormalizeLineEndings(replacement, lineEnding);
            }
        }

        // Retain exact original text and offsets for staging.
        return mutation with
        {
            StartOffset = firstMatch,
            Length = expected.Length,
            ExpectedText = expected,
            ReplacementText = replacement,
        };
    }

    private static int MapNormalizedOffset(string text, int normalizedOffset)
    {
        // Count CRLF pairs as one logical line break while preserving original offsets.
        var originalOffset = 0;

        // Advance through original text for each normalized character.
        for (var index = 0; index < normalizedOffset; index++)
        {
            // Skip the extra character in a CRLF pair.
            if (text[originalOffset] == '\r' && originalOffset + 1 < text.Length && text[originalOffset + 1] == '\n')
            {
                originalOffset++;
            }

            originalOffset++;
        }

        return originalOffset;
    }

    private static string? GetFirstLineEnding(string text)
    {
        // Use the first line break to preserve the local replacement style.
        for (var index = 0; index < text.Length; index++)
        {
            // Return an LF line break when it occurs first.
            if (text[index] == '\n')
            {
                return "\n";
            }

            // Distinguish CRLF pairs from standalone CR line breaks.
            if (text[index] == '\r')
            {
                return index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n" : "\r";
            }
        }

        return null;
    }

    private static string NormalizeLineEndings(string text, string lineEnding)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", lineEnding, StringComparison.Ordinal);
    }

    private static bool IsMutationPathPolicyViolation(string? path)
    {
        // Optional paths need no confinement check when omitted.
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        // Reject rooted paths and parent traversal regardless of separator style.
        var segments = path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Path.IsPathRooted(path)
            || segments.Contains("..", StringComparer.Ordinal);
    }

    private async Task<MutationSet> ResolveSemanticRenameMutationsAsync(
        MutationSet proposal,
        WorkspaceBaseline baseline,
        CancellationToken cancellationToken)
    {
        // Leave text-only proposals on the ordinary materialization path.
        Mutation[] semanticRenameRequests =
        [
            .. proposal.Mutations.Where(mutation => mutation.Type == MutationType.RenameSymbol),
        ];

        // Keep text-only operations unchanged.
        if (semanticRenameRequests.Length == 0)
        {
            return proposal;
        }

        // Require one supported semantic rename before resolving its symbol and new name.
        if (_semanticMutations is null)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                _prompts.Get(PromptFileNames.CorrectionMutationRenameSymbolSemanticUnavailable));
        }

        // Allow only one semantic rename in a batch.
        if (semanticRenameRequests.Length > 1)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                "A mutation proposal may contain only one RenameSymbol operation.");
        }

        // Bind the rename to semantic symbol evidence and the requested new name.
        var semanticRequest = semanticRenameRequests[0];
        var symbolId = semanticRequest.RelatedSymbolId
            ?? throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                "RenameSymbol requires relatedSymbolId from semantic symbol evidence.");
        var newName = semanticRequest.ReplacementText;

        // Require the new symbol name before semantic expansion.
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                "RenameSymbol requires replacementText set to the new symbol name.");
        }

        // Translate invalid semantic requests through the repairable-failure path.
        SemanticMutationResult semanticResult;
        try
        {
            semanticResult = await _semanticMutations.RenameSymbolAsync(
                new RenameSymbolMutationRequest
                {
                    SessionId = proposal.SessionId,
                    RunId = proposal.RunId,
                    WorkspaceId = baseline.WorkspaceId,
                    Baseline = baseline,
                    SymbolId = symbolId,
                    NewName = newName,
                    Rationale = proposal.Rationale,
                },
                cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"RenameSymbol proposal is invalid: {_sanitizer.Sanitize(exception.Message)}",
                exception);
        }
        catch (ArgumentException exception)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                $"RenameSymbol proposal is invalid: {_sanitizer.Sanitize(exception.Message)}",
                exception);
        }

        // Keep incomplete semantic coverage visible before returning the combined proposal.
        await PublishSemanticMutationWarningsAsync(
            proposal.SessionId,
            proposal.RunId,
            semanticResult,
            cancellationToken);

        // Reject overlapping text edits before combining the semantic rename with remaining operations.
        var semanticPaths = semanticResult.MutationSet.Mutations
            .Select(mutation => mutation.RelativePath.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Mutation[] nonSemantic =
        [
            .. proposal.Mutations.Where(mutation => mutation.Type != MutationType.RenameSymbol),
        ];
        var overlappingTextMutation = nonSemantic
            .Where(mutation => mutation.Type != MutationType.MoveFile)
            .Select(mutation => mutation.RelativePath.Replace('\\', '/'))
            .FirstOrDefault(semanticPaths.Contains);

        // Reject text edits that overlap files changed by the rename.
        if (overlappingTextMutation is not null)
        {
            throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                _prompts.Render(
                    PromptFileNames.CorrectionMutationRenameSymbolOverlap,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["RelativePath"] = overlappingTextMutation,
                    }));
        }

        // Merge project scope, risk, and validation policy with the expanded rename.
        string[] affectedProjects =
        [
            .. NullAsEmpty(proposal.AffectedProjects),
            .. semanticResult.MutationSet.AffectedProjects,
        ];
        return proposal with
        {
            Mutations = [.. semanticResult.MutationSet.Mutations, .. nonSemantic],
            AffectedProjects = affectedProjects
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray(),
            Risk = proposal.Risk > semanticResult.MutationSet.Risk
                ? proposal.Risk
                : semanticResult.MutationSet.Risk,
            ValidationPolicy = string.Equals(proposal.ValidationPolicy, "default", StringComparison.OrdinalIgnoreCase)
                ? semanticResult.MutationSet.ValidationPolicy
                : proposal.ValidationPolicy,
        };
    }

    private async Task PublishSemanticMutationWarningsAsync(
        SessionId sessionId,
        RunId runId,
        SemanticMutationResult semanticResult,
        CancellationToken cancellationToken)
    {
        // Report incomplete semantic coverage separately from individual warnings.
        if (semanticResult.Confidence != SemanticConfidenceLevel.FullSemantic)
        {
            await _events.PublishAsync(
                new SemanticMutationWarningObserved(
                    sessionId,
                    DateTimeOffset.UtcNow,
                    runId,
                    semanticResult.Confidence,
                    $"Semantic rename completed with {semanticResult.Confidence} confidence; review incomplete coverage before approving."),
                cancellationToken);
        }

        // Publish only sanitized, nonempty warning text.
        foreach (var warning in semanticResult.Warnings)
        {
            var sanitized = _sanitizer.Sanitize(warning);

            // Skip warning text removed by sanitization.
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                continue;
            }

            await _events.PublishAsync(
                new SemanticMutationWarningObserved(
                    sessionId,
                    DateTimeOffset.UtcNow,
                    runId,
                    semanticResult.Confidence,
                    sanitized),
                cancellationToken);
        }
    }

    private static MutationSet CreateHostOwnedMutationSet(
        MutationProposalSet proposal,
        SessionId sessionId,
        RunId runId,
        WorkspaceBaseline baseline,
        StringComparer pathComparer,
        bool allowExternalPaths)
    {
        // Index the baseline and track source spellings across ordered operations.
        var baselineFiles = baseline.Files.ToDictionary(
            item => NormalizePath(item.RelativePath),
            pathComparer);
        var sourceSpellings = new Dictionary<string, string>(pathComparer);
        var mutations = new List<Mutation>(proposal.Mutations.Count);

        // Normalize all endpoints before assigning host-owned operation data.
        foreach (var change in proposal.Mutations)
        {
            var requestedSource = NormalizeEndpoint(baseline.RepositoryPath, change.RelativePath, allowExternalPaths);
            var mutation = CreateHostOwnedMutation(change with { RelativePath = requestedSource }, baselineFiles);

            // Normalize the destination with the same endpoint policy.
            if (mutation.DestinationRelativePath is { } destinationPath)
            {
                mutation = mutation with { DestinationRelativePath = NormalizeEndpoint(baseline.RepositoryPath, destinationPath, allowExternalPaths) };
            }

            // Normalize project paths only when external paths are allowed.
            if (allowExternalPaths && mutation.ProjectFilePath is { } projectPath)
            {
                mutation = mutation with { ProjectFilePath = NormalizeEndpoint(baseline.RepositoryPath, projectPath, allowExternalPaths) };
            }

            // Preserve the current source spelling after earlier lifecycle operations.
            if (mutation.Type != MutationType.CreateFile
                && sourceSpellings.TryGetValue(requestedSource, out var currentSpelling))
            {
                mutation = mutation with { RelativePath = currentSpelling };
            }

            sourceSpellings[requestedSource] = mutation.RelativePath;

            // Remove the old source spelling after a delete or move.
            if (mutation.Type is MutationType.DeleteFile or MutationType.MoveFile)
            {
                sourceSpellings.Remove(requestedSource);
            }

            // Track the destination spelling for later batch operations.
            if (mutation.Type == MutationType.MoveFile && mutation.DestinationRelativePath is { } destination)
            {
                var normalizedDestination = NormalizePath(destination);
                sourceSpellings[normalizedDestination] = normalizedDestination;
            }

            mutations.Add(mutation);
        }

        // Bind the materialized batch to its host owner and captured baseline.
        return new MutationSet
        {
            MutationSetId = MutationSetId.New(),
            SessionId = sessionId,
            RunId = runId,
            WorkspaceId = baseline.WorkspaceId,
            BaselineCapturedAt = baseline.CapturedAt,
            BaselineRevision = baseline.GitRevision,
            Mutations = mutations,
            Rationale = proposal.Rationale,
            AffectedProjects = NullAsEmpty(proposal.AffectedProjects),
            ExpectedDiagnosticsResolved = NullAsEmpty(proposal.ExpectedDiagnosticsResolved),
            ExpectedTests = NullAsEmpty(proposal.ExpectedTests),
            Risk = proposal.Risk ?? MutationRisk.Medium,
            ValidationPolicy = "default",
        };
    }

    private static Mutation CreateHostOwnedMutation(
        MutationProposalChange change,
        IReadOnlyDictionary<string, WorkspaceFileHash> baselineFiles)
    {
        // Resolve existing source aliases against the captured baseline.
        ArgumentNullException.ThrowIfNull(change);
        var relativePath = NormalizePath(change.RelativePath);
        var baselineFile = baselineFiles.GetValueOrDefault(relativePath);

        // Use the captured spelling for an existing source file.
        if (baselineFile is not null && change is not CreateFileMutationProposal)
        {
            // Preserve the writer's distinct move endpoints while unifying existing source aliases.
            relativePath = NormalizePath(baselineFile.RelativePath);
        }

        // Whole-file operations retain exact baseline identity for the writer.
        var expectedIdentity = baselineFile is null
            ? null
            : new ExpectedFileIdentity
            {
                Sha256 = baselineFile.Sha256,
                ByteLength = baselineFile.Length,
            };

        // Copy only operation-specific data into fresh host-owned mutations.
        return change switch
        {
            CreateFileMutationProposal create => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.CreateFile,
                RelativePath = relativePath,
                Content = CreateContent(create.Content, newFile: true),
                ProjectFilePath = create.ProjectFilePath,
                ReplacementText = create.Content?.Text ?? string.Empty,
            },
            DeleteFileMutationProposal delete => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.DeleteFile,
                RelativePath = relativePath,
                BaselineSha256 = baselineFile?.Sha256,
                ExpectedIdentity = expectedIdentity,
                ProjectFilePath = delete.ProjectFilePath,
            },
            ReplaceTextMutationProposal replace => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.ReplaceText,
                RelativePath = relativePath,
                BaselineSha256 = baselineFile?.Sha256,
                ProjectFilePath = replace.ProjectFilePath,
                StartOffset = replace.StartOffset ?? -1,
                Length = replace.ExpectedText.Length,
                ExpectedText = replace.ExpectedText,
                ReplacementText = replace.ReplacementText,
                RelatedSymbolId = replace.RelatedSymbolId,
            },
            RenameSymbolMutationProposal rename => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.RenameSymbol,
                RelativePath = relativePath,
                BaselineSha256 = baselineFile?.Sha256,
                ProjectFilePath = rename.ProjectFilePath,
                ReplacementText = rename.ReplacementText,
                RelatedSymbolId = rename.RelatedSymbolId,
            },
            MoveFileMutationProposal move => new Mutation
            {
                MutationId = MutationId.New(),
                Type = MutationType.MoveFile,
                RelativePath = relativePath,
                BaselineSha256 = baselineFile?.Sha256,
                ExpectedIdentity = expectedIdentity,
                DestinationRelativePath = move.DestinationRelativePath,
                Content = move.Content is null ? null : CreateContent(move.Content, newFile: false),
                ProjectFilePath = move.ProjectFilePath,
            },
            _ => throw CreateRepairableMutationFailure(
                MalformedInvocationFailureKind.ArgumentSchemaMismatch,
                "The mutation proposal contains an unsupported operation."),
        };
    }

    private static FileContentDescriptor CreateContent(MutationProposalContent content, bool newFile)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new FileContentDescriptor
        {
            Text = content.Text,
            Encoding = content.Encoding ?? (newFile ? FileTextEncoding.Utf8 : null),
            Newline = content.Newline ?? (newFile ? FileNewline.Lf : null),
        };
    }

    private static IReadOnlyList<string> NullAsEmpty(IReadOnlyList<string>? values)
    {
        return values ?? [];
    }
}
