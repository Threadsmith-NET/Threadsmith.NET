namespace Threadsmith.Skills;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Threadsmith.Core;
using Threadsmith.Telemetry;

/// <summary>Projects native and Claude-style candidates through one Plan-39 catalog boundary.</summary>
public sealed class CompatibleSkillCatalog : ISkillCatalog, IAsyncSkillCatalog, IUpdatableSkillCatalog
{
    private const string PendingDigest = "0000000000000000000000000000000000000000000000000000000000000000";
    private const string Version = "0.0.0-claude-v1";
    private readonly ConcurrentDictionary<string, SkillCatalogCandidate> _exactCandidates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ClaudeSkillSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly IClaudeSkillCompatibilityCatalog _claude;
    private readonly ISkillCatalog _native;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemanticStartupProgress? _startupProgress;
    private SkillCatalogSnapshot _snapshot = new() { CreatedAt = DateTimeOffset.MinValue };

    /// <summary>Initializes a new instance of the <see cref="CompatibleSkillCatalog"/> class.</summary>
    public CompatibleSkillCatalog(ISkillCatalog native, IClaudeSkillCompatibilityCatalog claude, SemanticStartupProgress? startupProgress = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(claude);
        _startupProgress = startupProgress;
        _native = native;
        _claude = claude;
    }

    /// <inheritdoc />
    public SkillCatalogSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <inheritdoc />
    public async Task<SkillCatalogSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            using var parent = _startupProgress?.Begin("skills", "Compatible skill catalog", cancellationToken: cancellationToken);
            using var siblings = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Both catalogs have complete source configuration. Publish only after both refreshes join.
            var nativeTask = RefreshAsync("skills.native", "Native skill catalog", 0, _native.RefreshAsync);
            var claudeTask = RefreshAsync("skills.claude", "Claude skill catalog", 0, _claude.RefreshAsync);
            await Task.WhenAll(nativeTask, claudeTask);
            var claude = await claudeTask;

            async Task<T> RefreshAsync<T>(string id, string label, int order, Func<CancellationToken, Task<T>> refresh)
            {
                using var operation = _startupProgress?.Begin(id, label, order, "skills", siblings.Token);
                try
                {
                    var result = await refresh(siblings.Token);
                    operation?.Complete();
                    return result;
                }
                catch
                {
                    // Mark the original branch before cancelling its sibling.
                    operation?.Dispose();
                    await siblings.CancelAsync();
                    throw;
                }
            }

            // Merge native and compatibility metadata into one locked, deterministically ordered snapshot.
            SkillCatalogSnapshot next;
            lock (_gate)
            {
                next = new SkillCatalogSnapshot
                {
                    Generation = checked(_snapshot.Generation + 1),
                    Candidates = _native.Snapshot.Candidates
                        .Concat(claude.Select(ProjectMetadata))
                        .OrderBy(item => item.Metadata.SkillId.Value, StringComparer.Ordinal)
                        .ThenBy(item => item.Provenance.Scope)
                        .ThenBy(item => item.Provenance.Source, StringComparer.Ordinal)
                        .ToArray(),
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                _snapshot = next;
            }

            parent?.Complete();
            return next;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SkillCatalogCandidate> Search(SkillCatalogQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.MaximumResults < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "Skill search result limit must be 1-500.");
        }

        // Apply bounded metadata-only filters against the latest combined immutable snapshot.
        var text = string.IsNullOrWhiteSpace(query.Text) ? null : query.Text.Trim();
        return Snapshot.Candidates
            .Where(item => query.SkillId is null
                || string.Equals(item.Metadata.SkillId.Value, query.SkillId.Value, StringComparison.Ordinal))
            .Where(item => query.Scope is null || item.Provenance.Scope == query.Scope)
            .Where(item => text is null
                || item.Metadata.SkillId.Value.Contains(text, StringComparison.OrdinalIgnoreCase)
                || item.Metadata.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)
                || item.Metadata.Description.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Take(query.MaximumResults)
            .ToArray();
    }

    /// <inheritdoc />
    public SkillCatalogCandidate Resolve(string selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);

        // Normalize compatibility selectors before matching the shared metadata projection.
        var normalized = NormalizeClaudeSelector(selector);
        var parsed = SkillSelector.Parse(normalized);
        SkillCatalogCandidate[] matches =
        [
            .. Snapshot.Candidates
                .Where(item => string.Equals(
                    item.Metadata.SkillId.Value,
                    parsed.SkillId,
                    StringComparison.Ordinal))
                .Where(item => parsed.Version is null
                    || string.Equals(item.Metadata.Version, parsed.Version, StringComparison.Ordinal))
                .Where(item => parsed.Scope is null || item.Provenance.Scope == parsed.Scope)
                .Where(item => parsed.Digest is null
                    || string.Equals(item.Identity.Digest.Value, parsed.Digest, StringComparison.OrdinalIgnoreCase)),
        ];

        // Fall back only on zero matches; never choose arbitrarily among shared catalog matches.
        if (matches.Length == 0)
        {
            return _native.Resolve(selector);
        }

        if (matches.Length != 1)
        {
            throw new InvalidOperationException(
                $"Skill selector '{selector}' is ambiguous; select format, scope, version, and digest explicitly.");
        }

        return matches[0];
    }

    /// <inheritdoc />
    public async Task<SkillCatalogCandidate> ResolveAsync(
        string selector,
        CancellationToken cancellationToken = default)
    {
        // Delegate native selectors unchanged; compatibility names alone need source activation.
        var normalized = NormalizeClaudeSelector(selector);
        var parsed = SkillSelector.Parse(normalized);
        if (!parsed.SkillId.StartsWith("claude.", StringComparison.Ordinal))
        {
            return _native is IAsyncSkillCatalog asynchronous
                ? await asynchronous.ResolveAsync(selector, cancellationToken)
                : _native.Resolve(selector);
        }

        // Activate the selected source before admitting an exact digest or retaining its snapshot.
        var source = ResolveClaudeSource(parsed);
        ClaudeSkillSnapshot activated;
        try
        {
            activated = await _claude.ActivateAsync(source, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or DecoderFallbackException
            or CryptographicException)
        {
            return ProjectMetadata(source) with
            {
                Verification = SkillVerificationState.Invalid,
                VerificationReason = $"{exception.GetType().Name}: Claude source activation failed",
                Enabled = false,
            };
        }

        // Reject exact selections whose newly activated source digest no longer matches.
        var digest = activated.Candidate.Identity.Digest
            ?? throw new InvalidDataException("Claude skill activation did not produce an exact digest.");
        if (parsed.Digest is not null
            && !string.Equals(parsed.Digest, digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Claude skill source changed after exact selection.");
        }

        // Retain an exact host projection alongside the immutable activated content snapshot.
        var candidate = ProjectSnapshot(activated);
        _snapshots[digest] = activated;
        _exactCandidates[digest] = candidate;
        return candidate;
    }

    /// <inheritdoc />
    public SkillCatalogCandidate UpdateCandidate(SkillCatalogCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        // Update format-specific state and the combined projection under one publication lock.
        lock (_gate)
        {
            var isClaude = IsClaude(candidate);
            if (isClaude)
            {
                var key = candidate.Identity.Digest.Value;
                var pending = string.Equals(key, PendingDigest, StringComparison.Ordinal);
                if (!pending && !_snapshots.ContainsKey(key))
                {
                    throw new KeyNotFoundException("The activated Claude skill snapshot is no longer available.");
                }

                if (!pending)
                {
                    _exactCandidates[key] = candidate;
                }
            }
            else if (_native is IUpdatableSkillCatalog updatable)
            {
                candidate = updatable.UpdateCandidate(candidate);
            }

            // Replace matching scope/source identities while retaining exact native digest matching.
            SkillCatalogCandidate[] updated =
            [
                .. _snapshot.Candidates.Select(item =>
                    item.Provenance.Scope == candidate.Provenance.Scope
                    && string.Equals(
                        item.Metadata.SkillId.Value,
                        candidate.Metadata.SkillId.Value,
                        StringComparison.Ordinal)
                    && string.Equals(
                        item.Provenance.Source,
                        candidate.Provenance.Source,
                        StringComparison.Ordinal)
                    && (isClaude || string.Equals(
                        item.Identity.Digest.Value,
                        candidate.Identity.Digest.Value,
                        StringComparison.Ordinal))
                        ? candidate
                        : item),
            ];
            _snapshot = _snapshot with { Candidates = updated };
        }

        return candidate;
    }

    /// <summary>Reactivates one projected Claude candidate and rejects source or adapter changes.</summary>
    public async Task<(SkillCatalogCandidate Candidate, ClaudeSkillSnapshot Snapshot)> RevalidateAsync(
        SkillCatalogCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        // Pending metadata selects by scoped name; activated candidates retain exact digest selection.
        var selector = string.Equals(
            candidate.Identity.Digest.Value,
            PendingDigest,
            StringComparison.Ordinal)
            ? $"{candidate.Provenance.Scope}:{candidate.Metadata.SkillId.Value}"
            : SkillPolicyIdentity.FormatSelector(candidate);
        var exact = await ResolveAsync(selector, cancellationToken);
        if (exact.Verification == SkillVerificationState.Invalid)
        {
            throw new InvalidDataException(exact.VerificationReason);
        }

        // Return content from the exact snapshot retained by successful activation.
        var digest = exact.Identity.Digest.Value;
        var snapshot = _snapshots[digest];
        return (exact, snapshot);
    }

    /// <summary>Gets a cached immutable snapshot after exact verification.</summary>
    public ClaudeSkillSnapshot GetSnapshot(SkillCatalogCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return _snapshots.TryGetValue(candidate.Identity.Digest.Value, out var snapshot)
            ? snapshot
            : throw new InvalidOperationException("Claude skill content was not activated at this boundary.");
    }

    /// <summary>Returns whether a projected package is a Claude compatibility candidate.</summary>
    public static bool IsClaude(SkillCatalogCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return candidate.Metadata.SkillId.Value.StartsWith("claude.", StringComparison.Ordinal)
            && candidate.Provenance.Source.StartsWith("claude:", StringComparison.Ordinal);
    }

    private ClaudeSkillCandidate ResolveClaudeSource(SkillSelector selector)
    {
        var name = selector.SkillId["claude.".Length..];
        ClaudeSkillCandidate[] matches =
        [
            .. _claude.Candidates
                .Where(item => string.Equals(item.Identity.Name, name, StringComparison.Ordinal))
                .Where(item => selector.Scope is null || item.Identity.Scope == selector.Scope),
        ];

        // Require one source-scope match rather than guessing among configured roots.
        return matches.Length switch
        {
            0 => throw new KeyNotFoundException("Claude skill selector was not found."),
            1 => matches[0],
            _ => throw new InvalidOperationException(
                "Claude skill selector is ambiguous; select the source scope explicitly."),
        };
    }

    private static SkillCatalogCandidate ProjectMetadata(ClaudeSkillCandidate source)
    {
        return Project(source, PendingDigest, packageRoot: string.Empty, files: []);
    }

    private static SkillCatalogCandidate ProjectSnapshot(ClaudeSkillSnapshot snapshot)
    {
        var digest = snapshot.Candidate.Identity.Digest
            ?? throw new InvalidDataException("Claude skill snapshot has no digest.");
        return Project(snapshot.Candidate, digest, snapshot.PackageRoot, snapshot.Files);
    }

    private static SkillCatalogCandidate Project(
        ClaudeSkillCandidate source,
        string digest,
        string packageRoot,
        IReadOnlyList<ClaudeSkillSnapshotFile> files)
    {
        // Build format-neutral asset metadata without interpreting package runtime behavior.
        var skillId = $"claude.{source.Identity.Name}";
        SkillAssetMetadata[] assets =
        [
            .. files.Select(file => new SkillAssetMetadata
            {
                Path = file.Path,
                Bytes = file.Bytes,
                Sha256 = file.Sha256,
                Required = string.Equals(file.Path, "SKILL.md", StringComparison.Ordinal),
                Kind = string.Equals(file.Path, "SKILL.md", StringComparison.Ordinal)
                    ? "instructions"
                    : "reference",
            }),
        ];

        // Adapt compatibility instructions into the existing single procedure-step workflow.
        var step = new SkillWorkflowStep
        {
            StepId = "invoke",
            Kind = SkillWorkflowStepKind.InvokeProcedure,
            InstructionAsset = "SKILL.md",
        };

        // Preserve source provenance while leaving the projection unverified and disabled for external policy.
        return new SkillCatalogCandidate
        {
            Metadata = new SkillManifestMetadata
            {
                SkillId = new SkillId(skillId),
                PackageId = skillId,
                Version = Version,
                DisplayName = source.Identity.Name,
                Description = source.Description,
                Publisher = "claude-compatibility",
                License = "unspecified",
                Assets = assets,
                Requirements = new SkillRequirementSet
                {
                    OptionalTools = source.MappedTools,
                    MinimumTrust = source.Identity.Scope == SkillScope.Repository
                        ? RepositoryTrustLevel.TrustedRead
                        : RepositoryTrustLevel.UntrustedInspection,
                    MinimumHostVersion = "1.0.0",
                    MaximumHostVersion = "1.0.0",
                    Model = new SkillModelRequirements
                    {
                        RequiresToolCalls = source.MappedTools.Count > 0,
                        RequiresStructuredOutput = true,
                    },
                },
                Workflow = new SkillWorkflowDefinition
                {
                    WorkflowId = "claude-instruction",
                    Steps = [step],
                },
            },
            Identity = new SkillPackageIdentity(
                new SkillId(skillId),
                skillId,
                Version,
                new SkillDigest("sha256", digest),
                "claude-compatibility"),
            Provenance = new SkillPackageProvenance
            {
                Scope = source.Identity.Scope,
                Source = $"claude:{source.Identity.Source}",
                PackageRoot = packageRoot,
                DiscoveredAt = DateTimeOffset.UtcNow,
            },
            Verification = SkillVerificationState.Unverified,
            VerificationReason = source.Status == ClaudeSkillCompatibilityStatus.Unsupported
                ? "Claude compatibility requires unsupported runtime behavior"
                : "Claude compatibility metadata discovered; exact external enablement required",
            Enabled = false,
        };
    }

    private static string NormalizeClaudeSelector(string selector)
    {
        var value = selector.Trim();
        if (!value.StartsWith("claude:", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        // Parse compatibility scope/name syntax without broadening native selector semantics.
        var parts = value.Split(':', 3, StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !Enum.TryParse(parts[1], ignoreCase: true, out SkillScope scope))
        {
            throw new ArgumentException("Claude skill selector must be claude:<scope>:<name>.", nameof(selector));
        }

        return $"{scope}:claude.{parts[2]}";
    }
}

/// <summary>Verifies native packages or exact Claude source snapshots through one external policy.</summary>
public sealed class CompatibleSkillPackageVerifier : ISkillPackageVerifier
{
    private readonly CompatibleSkillCatalog _catalog;
    private readonly ISkillPackageVerifier _native;
    private readonly ISkillTrustPolicyProvider _policy;

    /// <summary>Initializes a new instance of the <see cref="CompatibleSkillPackageVerifier"/> class.</summary>
    public CompatibleSkillPackageVerifier(
        ISkillPackageVerifier native,
        CompatibleSkillCatalog catalog,
        ISkillTrustPolicyProvider policy)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(policy);
        _native = native;
        _catalog = catalog;
        _policy = policy;
    }

    /// <inheritdoc />
    public async Task<SkillCatalogCandidate> VerifyAsync(
        SkillCatalogCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!CompatibleSkillCatalog.IsClaude(candidate))
        {
            return await _native.VerifyAsync(candidate, cancellationToken);
        }

        // Reactivate exact bytes before evaluating unsupported behavior and external trust.
        try
        {
            (var exact, _) = await _catalog.RevalidateAsync(candidate, cancellationToken);
            var policy = _policy.Snapshot;
            var digest = exact.Identity.Digest.Value;
            if (exact.VerificationReason.Contains("unsupported runtime behavior", StringComparison.Ordinal))
            {
                return exact with
                {
                    Verification = SkillVerificationState.Invalid,
                    VerificationReason = "Claude skill requires unsupported runtime behavior",
                    Enabled = false,
                };
            }

            // Apply external identity/digest denials before considering an exact source allowlist.
            var allowlist = SkillPolicyIdentity.FormatAllowlistEntry(exact);
            var selector = SkillPolicyIdentity.FormatSelector(exact);
            if (policy.DeniedSkillIds.Contains(exact.Metadata.SkillId.Value)
                || policy.DeniedPublishers.Contains(exact.Metadata.Publisher)
                || policy.RevokedDigests.Contains(digest))
            {
                return exact with
                {
                    Verification = SkillVerificationState.Revoked,
                    VerificationReason = "Claude source identity or exact digest is denied/revoked",
                    Enabled = false,
                };
            }

            // Require exact allowlisting for trust and preserve explicit disablement independently.
            var allowlisted = policy.AllowlistedDigests.Contains(allowlist);
            var enabled = allowlisted && !policy.DisabledSelectors.Contains(selector);
            return exact with
            {
                Verification = allowlisted
                    ? SkillVerificationState.DigestAllowlisted
                    : SkillVerificationState.Unverified,
                VerificationReason = allowlisted
                    ? "exact Claude source digest externally allowlisted"
                    : "exact Claude source digest requires external enablement",
                Enabled = enabled,
            };
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or DecoderFallbackException
            or CryptographicException)
        {
            return candidate with
            {
                Verification = SkillVerificationState.Invalid,
                VerificationReason = $"{exception.GetType().Name}: Claude source verification failed",
                Enabled = false,
            };
        }
    }
}

/// <summary>Loads exact Claude instructions/resources or delegates native package content loading.</summary>
public sealed class CompatibleSkillContentLoader : ISkillContentLoader
{
    private readonly CompatibleSkillCatalog _catalog;
    private readonly ISkillContentLoader _native;
    private readonly SecretOutputSanitizer _sanitizer;

    /// <summary>Initializes a new instance of the <see cref="CompatibleSkillContentLoader"/> class.</summary>
    public CompatibleSkillContentLoader(
        ISkillContentLoader native,
        CompatibleSkillCatalog catalog,
        SecretOutputSanitizer sanitizer)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sanitizer);
        _native = native;
        _catalog = catalog;
        _sanitizer = sanitizer;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SkillContextSegment>> LoadAsync(
        SkillCatalogCandidate candidate,
        SkillWorkflowStep step,
        int maximumTokens,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(step);
        if (!CompatibleSkillCatalog.IsClaude(candidate))
        {
            return await _native.LoadAsync(candidate, step, maximumTokens, cancellationToken);
        }

        // Reject changed source identity before using compatibility instructions or resources.
        (var exact, var snapshot) = await _catalog.RevalidateAsync(
            candidate,
            cancellationToken);
        if (!string.Equals(
                exact.Identity.Digest.Value,
                candidate.Identity.Digest.Value,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException("Claude skill source changed before content loading.");
        }

        // Spend one budget on required instructions first, then ordered optional text resources.
        var segments = new List<SkillContextSegment>();
        var remaining = maximumTokens;
        AddSegment("SKILL.md", snapshot.Instructions, required: true);
        foreach (var resource in snapshot.Resources.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            AddSegment(resource.Key, resource.Value, required: false);
        }

        return segments;

        void AddSegment(string path, string content, bool required)
        {
            // Sanitize before charging context; required instructions fail rather than silently truncating.
            var sanitized = _sanitizer.Sanitize(content);
            var tokens = Math.Max(1, (sanitized.Length + 3) / 4);
            if (tokens > remaining)
            {
                if (required)
                {
                    throw new InvalidOperationException("Required Claude skill instructions exceed the content budget.");
                }

                return;
            }

            // Retain source integrity and invocation ownership only after content fits the budget.
            var file = snapshot.Files.Single(item =>
                string.Equals(item.Path, path, StringComparison.Ordinal));
            segments.Add(new SkillContextSegment
            {
                Package = candidate.Identity,
                StepId = step.StepId,
                AssetPath = path,
                Sha256 = file.Sha256,
                Content = sanitized,
                EstimatedTokens = tokens,
                Required = required,
            });
            remaining -= tokens;
        }
    }
}
