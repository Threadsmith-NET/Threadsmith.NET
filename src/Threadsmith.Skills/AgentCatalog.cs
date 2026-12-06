namespace Threadsmith.Skills;

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Separate agent discovery, management, and use-time authorization over native package checks.</summary>
public sealed class AgentCatalog : IAgentCatalog,
    ICommandHandler<ListAgentsCommand, IReadOnlyList<AgentCatalogCandidate>>,
    ICommandHandler<VerifyAgentCommand, AgentCatalogCandidate>,
    ICommandHandler<SetAgentEnabledCommand, AgentCatalogCandidate>, IDisposable
{
    private static readonly ImmutableHashSet<string> _reservedIds = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        ["explorer", "implementer", "securityReviewer", "testReviewer", "performanceReviewer", "architectureReviewer", "bugReviewer"]);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AgentPackageReader _reader;
    private readonly FileSkillTrustPolicyProvider _policy;
    private readonly SkillCatalogOptions _options;
    private ImmutableArray<SkillCatalogSource> _sources;
    private ImmutableArray<Entry> _entries = [];
    private IReadOnlyList<AgentCatalogCandidate> _snapshot = [];

    /// <summary>Initializes a new instance of the <see cref="AgentCatalog"/> class with independent agent policy.</summary>
    public AgentCatalog(
        IEnumerable<SkillCatalogSource> sources,
        string policyPath,
        SkillTrustPolicySnapshot? agentPolicy = null,
        SkillCatalogOptions? options = null,
        PolicyStoreResourceLimits? policyLimits = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyPath);
        if (!Path.GetFileName(policyPath).Equals("agent-policy.json", StringComparison.Ordinal))
        {
            throw new ArgumentException("Agent decisions require a separate agent-policy.json file.", nameof(policyPath));
        }

        _sources = [.. sources];
        if (_sources.Length is < 1 or > 3 || _sources.Select(source => source.Scope).Distinct().Count() != _sources.Length
            || _sources.Any(source => source.Scope is not (SkillScope.Maintained or SkillScope.User or SkillScope.Repository)
                || source.IsRepositoryControlled != (source.Scope == SkillScope.Repository)
                || source.IsMaintained != (source.Scope == SkillScope.Maintained)))
        {
            throw new ArgumentException("Agents support one installation, user, and repository root only.", nameof(sources));
        }

        _options = options ?? new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaximumPackages);
        _reader = new AgentPackageReader(_options);
        _policy = new FileSkillTrustPolicyProvider(policyPath, agentPolicy ?? new(), policyLimits);
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentCatalogCandidate> Snapshot => Volatile.Read(ref _snapshot);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentCatalogCandidate>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _entries = await DiscoverAsync(_sources, cancellationToken);
            Volatile.Write(ref _snapshot, _entries.Select(entry => entry.Candidate).ToImmutableArray());
            return Snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Moves the repository source within the existing host repository-binding transaction.</summary>
    public async Task BindRepositoryAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var sources = _sources.Select(source => source.IsRepositoryControlled
                ? source with { RootPath = Path.Combine(Path.GetFullPath(repositoryRoot), ".threadsmith", "agents") }
                : source).ToImmutableArray();
            var entries = await DiscoverAsync(sources, cancellationToken);
            entries = await VerifySelectedAsync(entries, _entries, null, cancellationToken);
            _sources = sources;
            _entries = entries;
            Volatile.Write(ref _snapshot, entries.Select(entry => entry.Candidate).ToImmutableArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentCatalogCandidate>> HandleAsync(ListAgentsCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Restore only selected/maintained or explicitly verified entries; discovery itself stays metadata-only.
            var previous = _entries;
            _entries = await DiscoverAsync(_sources, cancellationToken);
            _entries = await VerifySelectedAsync(_entries, previous, command.AgentId, cancellationToken);
            Volatile.Write(ref _snapshot, _entries.Select(entry => entry.Candidate).ToImmutableArray());
            return _entries.Select(entry => entry.Candidate)
                .Where(candidate => command.AgentId is null || candidate.AgentId == command.AgentId).ToImmutableArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<AgentCatalogCandidate> HandleAsync(VerifyAgentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ManageAsync(command.AgentId, null, command.Expected, cancellationToken);
    }

    /// <inheritdoc />
    public Task<AgentCatalogCandidate> HandleAsync(SetAgentEnabledCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ManageAsync(command.AgentId, command.Enabled, command.Expected, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AgentVerifiedSnapshot> ResolveAsync(AgentId agentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Refresh package identity and collisions before verifying the requested persona.
            await RediscoverForSelectionAsync(cancellationToken);
            var verified = await VerifyAsync(Select(agentId), cancellationToken);
            Update(verified.Entry);

            // Admission requires a verified and enabled package at the point of use.
            if (!verified.Entry.Candidate.Enabled || verified.Snapshot is null)
            {
                throw new InvalidOperationException($"Agent '{agentId.Value}' refused: {verified.Entry.Candidate.Reason}");
            }

            return verified.Snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RevalidateAsync(AgentVerifiedSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var current = await ResolveAsync(snapshot.Identity.AgentId, cancellationToken);
        if (current.Identity != snapshot.Identity || current.Provenance.Scope != snapshot.Provenance.Scope
            || current.Provenance.Source != snapshot.Provenance.Source || current.Provenance.PackageRoot != snapshot.Provenance.PackageRoot)
        {
            throw new InvalidOperationException($"Agent '{snapshot.Identity.AgentId.Value}' changed; select and verify the current package.");
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private async Task<ImmutableArray<Entry>> VerifySelectedAsync(
        ImmutableArray<Entry> entries,
        ImmutableArray<Entry> previous,
        AgentId? agentId,
        CancellationToken cancellationToken)
    {
        var result = ImmutableArray.CreateBuilder<Entry>(entries.Length);
        foreach (var entry in entries)
        {
            var candidate = entry.Candidate;
            var old = FindVerifiedEntry(previous, entry);
            var policy = _policy.Snapshot;
            var selected = (agentId is null || candidate.AgentId == agentId)
                && candidate.Identity is not null && (candidate.Provenance.Scope == SkillScope.Maintained
                || policy.EnabledSelectors.Contains(Selector(candidate))
                || policy.DisabledSelectors.Contains(Selector(candidate))
                || policy.AllowlistedDigests.Contains(Allowlist(candidate))
                || old is not null);
            var current = selected && candidate.Selectable
                ? (await VerifyAsync(entry, cancellationToken)).Entry
                : candidate.Selectable ? old ?? entry : entry;
            result.Add(current);
        }

        return result.MoveToImmutable();
    }

    private async Task<AgentCatalogCandidate> ManageAsync(
        AgentId agentId,
        bool? enabled,
        AgentCatalogCandidate? expected,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Rediscover before acting and refuse stale dialog rows instead of approving replacements.
            await RediscoverForSelectionAsync(cancellationToken);
            var entry = Select(agentId);
            if (expected is not null && !SamePackage(expected, entry.Candidate))
            {
                throw new InvalidOperationException($"Agent '{agentId.Value}' changed; close and reopen Agents.");
            }

            var verified = await VerifyAsync(entry, cancellationToken);
            if (enabled is { } desired && verified.Snapshot is not null
                && verified.Entry.Candidate.Verification is not (SkillVerificationState.Invalid or SkillVerificationState.Revoked))
            {
                // The catalog gate serializes the shared store's exact read/modify/write operation.
                await _policy.SetExactEnabledAsync(Selector(entry.Candidate), Allowlist(entry.Candidate), desired, cancellationToken);
                verified = await VerifyAsync(entry, cancellationToken);
            }

            Update(verified.Entry);
            return verified.Entry.Candidate;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ImmutableArray<Entry>> DiscoverAsync(ImmutableArray<SkillCatalogSource> sources, CancellationToken cancellationToken)
    {
        var entries = new List<Entry>();
        foreach (var source in sources.OrderBy(source => source.Scope))
        {
            foreach (var root in PackageDirectoryDiscovery.Enumerate(source.RootPath, _options.MaximumPackages, cancellationToken))
            {
                if (!File.Exists(Path.Combine(root, "agent.json")))
                {
                    continue;
                }

                if (entries.Count >= _options.MaximumPackages)
                {
                    throw new InvalidDataException("Agent catalog exceeds its package limit.");
                }

                var candidate = new AgentCatalogCandidate
                {
                    AgentId = new(Path.GetFileName(root)),
                    DisplayName = Path.GetFileName(root),
                    Provenance = new()
                    {
                        Scope = source.Scope,
                        Source = source.Source,
                        PackageRoot = Path.GetFullPath(root),
                        DiscoveredAt = DateTimeOffset.UtcNow,
                    },
                    Reason = "Metadata discovered; use /agents verify <agentId>.",
                };
                try
                {
                    var metadata = await _reader.ReadAsync(root, cancellationToken);
                    candidate = candidate with
                    {
                        AgentId = metadata.AgentId,
                        Identity = new(metadata.AgentId, metadata.PackageId, metadata.Version, new("sha256", AgentPackageReader.ComputeDigest(metadata)), metadata.Publisher),
                        DisplayName = metadata.DisplayName,
                        Description = metadata.Description,
                        Selectable = true,
                    };
                    entries.Add(new(candidate, metadata));
                }
                catch (Exception exception) when (IsPackageFailure(exception))
                {
                    candidate = candidate with
                    {
                        Verification = SkillVerificationState.Invalid,
                        Reason = $"Invalid agent manifest ({exception.GetType().Name}); repair agent.json and reopen Agents.",
                    };
                    entries.Add(new(candidate, null));
                }
            }
        }

        // Reserve shipped selectors independently of shipped files and never pick a collision by search order.
        var conflicts = entries.Where(entry => entry.Metadata is not null)
            .GroupBy(entry => entry.Candidate.AgentId.Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && !_reservedIds.Contains(group.Key))
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var candidates = entries.Select(entry =>
        {
            var candidate = entry.Candidate;
            var reason = _reservedIds.Contains(candidate.AgentId.Value) && candidate.Provenance.Scope != SkillScope.Maintained
                ? "Reserved shipped agent ID; choose a different agentId."
                : conflicts.Contains(candidate.AgentId.Value)
                    ? "Conflicting agent ID across package sources; rename or remove a conflicting package."
                    : null;
            if (reason is null)
            {
                return entry;
            }

            return entry with
            {
                Candidate = candidate with { Selectable = false, Enabled = false, Verification = SkillVerificationState.Invalid, Reason = reason },
            };
        }).OrderBy(entry => entry.Candidate.AgentId.Value, StringComparer.Ordinal)
            .ThenBy(entry => entry.Candidate.Provenance.Scope);
        return [.. candidates];
    }

    private async Task<(Entry Entry, AgentVerifiedSnapshot? Snapshot)> VerifyAsync(Entry entry, CancellationToken cancellationToken)
    {
        var candidate = entry.Candidate;
        if (!candidate.Selectable || entry.Metadata is not { } metadata || candidate.Identity is not { } identity)
        {
            return (entry, null);
        }

        // Apply deny and revocation before loading persona bytes or considering trust.
        var policy = _policy.Snapshot;
        if (policy.DeniedSkillIds.Contains(candidate.AgentId.Value) || policy.DeniedPublishers.Contains(identity.Publisher)
            || policy.RevokedDigests.Contains(identity.Digest.Value)
            || (metadata.Signature is { } signature && policy.RevokedSigners.Contains(signature.SignerId)))
        {
            return (entry with
            {
                Candidate = candidate with { Verification = SkillVerificationState.Revoked, Enabled = false, Reason = "Agent denied or revoked by external policy; contact the policy owner." },
            }, null);
        }

        try
        {
            var snapshot = await _reader.VerifyAsync(metadata, candidate.Provenance, cancellationToken);
            var trust = PackageTrustEvaluator.VerifyPackageTrust(identity.Digest.Value, candidate.Provenance.Scope, Allowlist(candidate), metadata.Signature, policy);
            var enabled = trust.State is SkillVerificationState.Maintained or SkillVerificationState.DigestAllowlisted
                || (trust.State == SkillVerificationState.SignedTrusted && policy.EnabledSelectors.Contains(Selector(candidate)));
            enabled &= !policy.DisabledSelectors.Contains(Selector(candidate));
            return (entry with
            {
                Verified = true,
                Candidate = candidate with
                {
                    Verification = trust.State,
                    Enabled = enabled,
                    Reason = trust.Reason + (enabled ? "; enabled." : $"; disabled. Use /agents enable {candidate.AgentId.Value} after reviewing this exact package."),
                },
            }, snapshot);
        }
        catch (Exception exception) when (IsPackageFailure(exception))
        {
            return (entry with
            {
                Candidate = candidate with { Verification = SkillVerificationState.Invalid, Enabled = false, Reason = $"Agent integrity check failed ({exception.GetType().Name}); repair the package, then verify again." },
            }, null);
        }
    }

    private Entry Select(AgentId agentId)
    {
        var matches = _entries.Where(entry => entry.Candidate.AgentId == agentId && entry.Candidate.Selectable).ToArray();
        if (matches.Length == 1)
        {
            return matches[0];
        }

        var reasons = _entries.Where(entry => entry.Candidate.AgentId == agentId)
            .Select(entry => $"{entry.Candidate.Provenance.Source}: {entry.Candidate.Reason}");
        throw new InvalidOperationException($"Agent '{agentId.Value}' is unavailable or ambiguous. {string.Join(" ", reasons)} Use /agents manage.");
    }

    private async Task RediscoverForSelectionAsync(CancellationToken cancellationToken)
    {
        // Keep verified display state for unchanged peers. ResolveAsync still verifies the selected package.
        var discovered = await DiscoverAsync(_sources, cancellationToken);
        _entries = [.. discovered.Select(entry => FindVerifiedEntry(_entries, entry) ?? entry)];
    }

    private static Entry? FindVerifiedEntry(ImmutableArray<Entry> previous, Entry entry) => entry.Candidate.Selectable
        ? previous.FirstOrDefault(item => item.Verified && SamePackage(item.Candidate, entry.Candidate)
            && item.Metadata?.Signature == entry.Metadata?.Signature)
        : null;

    private void Update(Entry entry)
    {
        _entries = [.. _entries.Select(current => SamePackage(current.Candidate, entry.Candidate) ? entry : current)];
        Volatile.Write(ref _snapshot, _entries.Select(current => current.Candidate).ToImmutableArray());
    }

    private static bool SamePackage(AgentCatalogCandidate left, AgentCatalogCandidate right) => left.Identity == right.Identity
        && left.Provenance.Scope == right.Provenance.Scope && left.Provenance.Source == right.Provenance.Source
        && left.Provenance.PackageRoot == right.Provenance.PackageRoot;

    private static string Selector(AgentCatalogCandidate candidate) => $"{candidate.Provenance.Scope}:{candidate.AgentId.Value}@{candidate.Identity?.Version}+{candidate.Identity?.Digest.Value}";

    private static string Allowlist(AgentCatalogCandidate candidate) => $"{candidate.Identity?.Digest.Value}|{candidate.Identity?.Publisher}|{candidate.Provenance.Source}";

    private static bool IsPackageFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or CryptographicException or FormatException or DecoderFallbackException;

    private sealed record Entry(AgentCatalogCandidate Candidate, AgentManifestMetadata? Metadata, bool Verified = false);
}
