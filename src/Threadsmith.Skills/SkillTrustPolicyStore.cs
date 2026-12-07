namespace Threadsmith.Skills;

using System.Text.Json;
using Threadsmith.Core;

/// <summary>Provides repository-excluding skill signer, allowlist, revocation, and enablement policy.</summary>
public interface ISkillTrustPolicyProvider
{
    /// <summary>Gets the current immutable policy snapshot.</summary>
    SkillTrustPolicySnapshot Snapshot { get; }

    /// <summary>Explicitly allowlists/enables or disables one exact package outside repository control.</summary>
    Task SetEnabledAsync(
        SkillCatalogCandidate candidate,
        bool enabled,
        CancellationToken cancellationToken = default);
}

/// <summary>Immutable policy provider useful for organization policy and tests.</summary>
public sealed class FixedSkillTrustPolicyProvider : ISkillTrustPolicyProvider
{
    /// <summary>Initializes a new instance of the <see cref="FixedSkillTrustPolicyProvider"/> class.</summary>
    public FixedSkillTrustPolicyProvider(SkillTrustPolicySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Snapshot = snapshot;
    }

    /// <inheritdoc />
    public SkillTrustPolicySnapshot Snapshot { get; }

    /// <inheritdoc />
    public Task SetEnabledAsync(
        SkillCatalogCandidate candidate,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("This skill trust policy provider is immutable.");
    }
}

/// <summary>Atomically persists user-authorized exact digests and disabled selectors outside repositories.</summary>
public sealed class FileSkillTrustPolicyProvider : ISkillTrustPolicyProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly SkillTrustPolicySnapshot _basePolicy;
    private readonly PolicyStoreResourceLimits _limits;
    private readonly Lock _gate = new();
    private readonly string _path;
    private UserSkillPolicy _userPolicy;

    /// <summary>Initializes a new instance of the <see cref="FileSkillTrustPolicyProvider"/> class.</summary>
    public FileSkillTrustPolicyProvider(
        string path,
        SkillTrustPolicySnapshot basePolicy,
        PolicyStoreResourceLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(basePolicy);
        _path = Path.GetFullPath(path);
        _basePolicy = basePolicy;
        _limits = limits ?? new();
        _limits.Validate();
        _userPolicy = Load(_path);
    }

    /// <inheritdoc />
    public SkillTrustPolicySnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return Merge(_basePolicy, _userPolicy);
            }
        }
    }

    /// <inheritdoc />
    public Task SetEnabledAsync(
        SkillCatalogCandidate candidate,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return SetExactEnabledAsync(
            SkillPolicyIdentity.FormatSelector(candidate),
            SkillPolicyIdentity.FormatAllowlistEntry(candidate),
            enabled,
            cancellationToken);
    }

    /// <summary>Persists exact package facts for an independently owned package-policy instance.</summary>
    internal async Task SetExactEnabledAsync(
        string selector,
        string allowlistEntry,
        bool enabled,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Derive the proposed update from a locked policy snapshot.
        UserSkillPolicy next;
        lock (_gate)
        {
            var allowlisted = _userPolicy.AllowlistedPackages.ToHashSet(StringComparer.Ordinal);
            var enabledSelectors = _userPolicy.EnabledSelectors.ToHashSet(StringComparer.Ordinal);
            var disabled = _userPolicy.DisabledSelectors.ToHashSet(StringComparer.Ordinal);

            // Toggle enablement without discarding the exact package allowlist entry on disable.
            if (enabled)
            {
                allowlisted.Add(allowlistEntry);
                enabledSelectors.Add(selector);
                disabled.Remove(selector);
            }
            else
            {
                enabledSelectors.Remove(selector);
                disabled.Add(selector);
            }

            // Preserve stable ordinal ordering in the proposed persisted policy sets.
            next = new UserSkillPolicy
            {
                SchemaVersion = 1,
                AllowlistedPackages = [.. allowlisted.OrderBy(item => item, StringComparer.Ordinal)],
                EnabledSelectors = [.. enabledSelectors.OrderBy(item => item, StringComparer.Ordinal)],
                DisabledSelectors = [.. disabled.OrderBy(item => item, StringComparer.Ordinal)],
            };
        }

        // Validate structure and encoded capacity before touching policy storage.
        ValidatePolicy(next);
        var content = JsonSerializer.Serialize(next, JsonOptions) + Environment.NewLine;
        if (System.Text.Encoding.UTF8.GetByteCount(content) > _limits.MaximumPolicyFileBytes)
        {
            throw new InvalidDataException("User skill policy exceeds its byte limit.");
        }

        // Prepare the user-policy directory without publishing the proposed in-memory snapshot.
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Replace through a temporary file and update memory only after the move succeeds.
        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                content,
                cancellationToken);
            await MovePolicyFileAsync(temporary, _path, cancellationToken);
            lock (_gate)
            {
                _userPolicy = next;
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static async Task MovePolicyFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception exception) when (
                attempt < 9
                && exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private UserSkillPolicy Load(string path)
    {
        if (!File.Exists(path))
        {
            return new UserSkillPolicy();
        }

        // Reject oversized persisted policy before reading and deserializing it.
        var info = new FileInfo(path);
        if (info.Length > _limits.MaximumPolicyFileBytes)
        {
            throw new InvalidDataException("User skill policy exceeds its byte limit.");
        }

        // Accept the loaded snapshot only after its version and collection bounds are checked.
        var policy = JsonSerializer.Deserialize<UserSkillPolicy>(File.ReadAllText(path))
            ?? throw new InvalidDataException("User skill policy is empty.");
        ValidatePolicy(policy);
        return policy;
    }

    private void ValidatePolicy(UserSkillPolicy policy)
    {
        if (policy.SchemaVersion != 1
            || policy.AllowlistedPackages.Count > _limits.MaximumSkillPolicyEntries
            || policy.EnabledSelectors.Count > _limits.MaximumSkillPolicyEntries
            || policy.DisabledSelectors.Count > _limits.MaximumSkillPolicyEntries
            || policy.AllowlistedPackages
                .Concat(policy.EnabledSelectors)
                .Concat(policy.DisabledSelectors)
                .Any(item => string.IsNullOrWhiteSpace(item) || item.Length > _limits.MaximumSkillPolicyItemCharacters))
        {
            throw new InvalidDataException("User skill policy is invalid or exceeds its bounds.");
        }
    }

    private static SkillTrustPolicySnapshot Merge(
        SkillTrustPolicySnapshot basePolicy,
        UserSkillPolicy userPolicy)
    {
        return basePolicy with
        {
            AllowlistedDigests = basePolicy.AllowlistedDigests
                .Concat(userPolicy.AllowlistedPackages)
                .ToHashSet(StringComparer.Ordinal),
            EnabledSelectors = basePolicy.EnabledSelectors
                .Concat(userPolicy.EnabledSelectors)
                .ToHashSet(StringComparer.Ordinal),
            DisabledSelectors = basePolicy.DisabledSelectors
                .Concat(userPolicy.DisabledSelectors)
                .ToHashSet(StringComparer.Ordinal),
        };
    }

    private sealed record UserSkillPolicy
    {
        public int SchemaVersion { get; init; } = 1;

        public IReadOnlyList<string> AllowlistedPackages { get; init; } = [];

        public IReadOnlyList<string> EnabledSelectors { get; init; } = [];

        public IReadOnlyList<string> DisabledSelectors { get; init; } = [];
    }
}
