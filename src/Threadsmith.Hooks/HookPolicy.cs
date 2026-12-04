namespace Threadsmith.Hooks;

using System.Security.Cryptography;
using System.Text.Json;
using Threadsmith.Core;

/// <summary>Normalizes declarations and computes immutable configuration fingerprints.</summary>
public static class HookDescriptorValidator
{
    private const int MaximumHandlers = 64;

    /// <summary>Validates, fingerprints, and deterministically orders declarations.</summary>
    public static IReadOnlyList<HookHandlerDescriptor> Normalize(
        IEnumerable<HookHandlerDescriptor> descriptors,
        HookResourceLimits? resourceLimits = null)
    {
        // Validate resource settings and reject an oversized declaration set.
        ArgumentNullException.ThrowIfNull(descriptors);
        var options = resourceLimits ?? new();
        options.Validate();
        HookHandlerDescriptor[] source = [.. descriptors];
        if (source.Length > options.MaximumHandlers)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptors), "The configured hook handler limit was exceeded.");
        }

        // Normalize authority and deterministically order unique handler identities.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HookHandlerDescriptor[] normalized = [.. source.Select(descriptor => NormalizeOne(descriptor, options))
            .OrderBy(descriptor => descriptor.Priority)
            .ThenBy(descriptor => descriptor.Scope)
            .ThenBy(descriptor => descriptor.Identity.Id.Value, StringComparer.Ordinal)
            .ThenBy(descriptor => descriptor.Identity.Version, StringComparer.Ordinal)
            .Select(descriptor => ids.Add(descriptor.Identity.Id.Value)
                ? descriptor
                : throw new ArgumentException($"Duplicate hook handler id '{descriptor.Identity.Id}'.", nameof(descriptors)))];

        // Account for every enabled handler's complete timeout budget, including configured retries.
        var aggregateSeconds = normalized.Where(descriptor => descriptor.Enabled)
            .Sum(descriptor => descriptor.Limits.Timeout.TotalSeconds * ((long)descriptor.Limits.MaximumRetries + 1));
        if (aggregateSeconds > TimeSpan.FromMilliseconds(options.MaximumAggregateTimeoutMilliseconds).TotalSeconds)
        {
            throw new ArgumentException("The aggregate configured hook run budget exceeds the configured limit.", nameof(descriptors));
        }

        return normalized;
    }

    /// <summary>Computes the stable digest over authority-relevant normalized configuration.</summary>
    public static HookConfigurationDigest ComputeDigest(HookHandlerDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        // Canonicalize authority-relevant fields, including point and secret-reference ordering.
        var digestInput = new
        {
            descriptor.SchemaVersion,
            Id = descriptor.Identity.Id.Value,
            descriptor.Identity.Version,
            descriptor.Scope,
            descriptor.AdapterKind,
            descriptor.Enabled,
            HookPoints = descriptor.HookPoints.OrderBy(point => point).ToArray(),
            descriptor.Target,
            descriptor.RequestedAuthority,
            descriptor.RequestedFailureMode,
            descriptor.Limits,
            descriptor.RequestedDataScope,
            SecretReferences = descriptor.SecretReferences.Order(StringComparer.Ordinal).ToArray(),
            descriptor.Idempotent,
            descriptor.Priority,
        };

        // Fingerprint canonical input for exact approval and managed-grant matching.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(digestInput);
        return new HookConfigurationDigest(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    /// <summary>Reports whether a point is an eligible managed-blocking pre-action boundary.</summary>
    public static bool AllowsBlocking(HookPoint point)
    {
        return point is HookPoint.BeforeModelRequest
        or HookPoint.BeforeToolInvocation
        or HookPoint.MutationStaged
        or HookPoint.BeforeValidation;
    }

    private static HookHandlerDescriptor NormalizeOne(HookHandlerDescriptor descriptor, HookResourceLimits options)
    {
        // Reject unsupported schema, empty identity/target, and excessive declaration metadata.
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Identity.Id.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Identity.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Target);
        if (descriptor.SchemaVersion != 1 || (descriptor.HookPoints.Count < 1 || descriptor.HookPoints.Count > options.MaximumHookPoints))
        {
            throw new ArgumentException("A hook declaration must use schema 1 and contain points within the configured limit.", nameof(descriptor));
        }

        if (descriptor.Target.Length > options.MaximumTargetCharacters
            || descriptor.Identity.Id.Value.Length > options.MaximumIdCharacters
            || descriptor.Identity.Version.Length > options.MaximumVersionCharacters
            || descriptor.SecretReferences.Count > options.MaximumSecretReferences
            || descriptor.SecretReferences.Any(secret => secret.Length > options.MaximumSecretReferenceCharacters || !secret.StartsWith("secrets:", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Hook identity, target, or secret-reference bounds are invalid.", nameof(descriptor));
        }

        // Reject unusable execution limits and overflowing retry counts.
        var limits = descriptor.Limits;
        if (limits.Timeout <= TimeSpan.Zero
            || limits.MaximumInputBytes <= 0
            || limits.MaximumOutputBytes <= 0
            || limits.MaximumConcurrency <= 0
            || limits.MaximumRetries is < 0 or int.MaxValue)
        {
            throw new ArgumentException("Hook resource limits are invalid.", nameof(descriptor));
        }

        // Canonicalize collections while keeping repository authority advisory and fail-open.
        HookPoint[] points = [.. descriptor.HookPoints.Distinct().OrderBy(point => point)];
        string[] secrets = [.. descriptor.SecretReferences.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var normalized = descriptor with
        {
            HookPoints = points,
            SecretReferences = secrets,
            RequestedAuthority = descriptor.Scope == HookHandlerScope.Repository
                ? HookAuthority.Advisory
                : descriptor.RequestedAuthority,
            RequestedFailureMode = descriptor.Scope == HookHandlerScope.Repository
                ? HookFailureMode.FailOpen
                : descriptor.RequestedFailureMode,
        };

        // Bind the final normalized authority snapshot to its configuration identity.
        return normalized with
        {
            Identity = normalized.Identity with { ConfigurationDigest = ComputeDigest(normalized) },
        };
    }
}

/// <summary>Evaluates repository approval and externally trusted managed-policy grants.</summary>
public sealed class HookPolicyEvaluator
{
    private readonly IReadOnlyList<HookManagedPolicyGrant> _grants;
    private readonly IHookStore _store;

    /// <summary>Initializes a new instance of the <see cref="HookPolicyEvaluator"/> class.</summary>
    public HookPolicyEvaluator(IHookStore store, IEnumerable<HookManagedPolicyGrant>? grants = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _grants = [.. (grants ?? []).OrderBy(grant => grant.AuthoritySource, StringComparer.Ordinal)];
    }

    /// <summary>Evaluates one declaration against exact repository approval and managed grants.</summary>
    internal async Task<HookEligibilityDecision> EvaluateAsync(
        HookHandlerDescriptor descriptor,
        HookPoint point,
        string? repositoryIdentity,
        CancellationToken cancellationToken)
    {
        if (!descriptor.Enabled || !descriptor.HookPoints.Contains(point))
        {
            return HookEligibilityDecision.Ineligible("disabled-or-point-not-declared");
        }

        // Repository hooks require exact approval and never acquire managed-blocking authority.
        if (descriptor.Scope == HookHandlerScope.Repository)
        {
            if (string.IsNullOrWhiteSpace(repositoryIdentity))
            {
                return HookEligibilityDecision.Ineligible("repository-identity-required");
            }

            var approval = await _store.GetApprovalAsync(
                repositoryIdentity,
                descriptor.Identity,
                cancellationToken);
            if (approval is null
                || !string.Equals(approval.Target, descriptor.Target, StringComparison.Ordinal)
                || !approval.HookPoints.SequenceEqual(descriptor.HookPoints)
                || !approval.SecretReferences.SequenceEqual(descriptor.SecretReferences, StringComparer.Ordinal))
            {
                return HookEligibilityDecision.Ineligible("exact-repository-approval-required");
            }

            return HookEligibilityDecision.Advisory(
                descriptor.RequestedDataScope & ~HookDataScope.SensitiveContent,
                descriptor.SecretReferences);
        }

        // A trusted identity/point grant can elevate only an eligible pre-action boundary.
        var grant = _grants.FirstOrDefault(candidate =>
            candidate.HandlerIdentity == descriptor.Identity
            && candidate.HookPoints.Contains(point));
        if (grant is null || !HookDescriptorValidator.AllowsBlocking(point))
        {
            return HookEligibilityDecision.Advisory(
                descriptor.RequestedDataScope & ~HookDataScope.SensitiveContent,
                descriptor.SecretReferences);
        }

        // Intersect data and secret access with the grant while retaining its denial-code authority.
        return new HookEligibilityDecision(
            true,
            HookAuthority.ManagedBlocking,
            grant.FailureMode,
            descriptor.RequestedDataScope & grant.DataScope,
            [.. descriptor.SecretReferences.Intersect(grant.SecretReferences, StringComparer.Ordinal)],
            grant.AuthoritySource,
            grant.AllowedDenialCodes,
            null);
    }
}

/// <summary>Internal immutable effective eligibility and authority decision.</summary>
internal sealed record HookEligibilityDecision(
    bool Eligible,
    HookAuthority Authority,
    HookFailureMode FailureMode,
    HookDataScope DataScope,
    IReadOnlyList<string> SecretReferences,
    string? AuthoritySource,
    IReadOnlyList<string> AllowedDenialCodes,
    string? Reason)
{
    /// <summary>Creates an ineligible decision.</summary>
    public static HookEligibilityDecision Ineligible(string reason)
    {
        return new(false, HookAuthority.Advisory, HookFailureMode.FailOpen, HookDataScope.Metadata, [], null, [], reason);
    }

    /// <summary>Creates an advisory eligible decision.</summary>
    public static HookEligibilityDecision Advisory(
        HookDataScope dataScope,
        IReadOnlyList<string>? secretReferences = null)
    {
        return new(
            true,
            HookAuthority.Advisory,
            HookFailureMode.FailOpen,
            dataScope,
            secretReferences ?? [],
            null,
            [],
            null);
    }
}
