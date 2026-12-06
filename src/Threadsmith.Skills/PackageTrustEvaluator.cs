namespace Threadsmith.Skills;

using System.Security.Cryptography;
using Threadsmith.Core;

/// <summary>Shared native package signature and exact-tuple checks; policy instances remain separate.</summary>
internal static class PackageTrustEvaluator
{
    /// <summary>Evaluates shared signature and exact-tuple semantics against an independently owned policy.</summary>
    internal static (SkillVerificationState State, string Reason) VerifyPackageTrust(
        string digest,
        SkillScope scope,
        string allowlistEntry,
        SkillSignatureEnvelope? signature,
        SkillTrustPolicySnapshot policy)
    {
        // Classify host-shipped provenance first; external packages need an exact policy trust route.
        if (scope == SkillScope.Maintained)
        {
            return (SkillVerificationState.Maintained, "immutable host-shipped package integrity verified");
        }

        // Accept an exact digest/publisher/source tuple before considering detached signatures.
        if (policy.AllowlistedDigests.Contains(allowlistEntry))
        {
            return (SkillVerificationState.DigestAllowlisted, "exact digest/publisher/source tuple allowlisted");
        }

        // Require a detached signature whose signer is trusted by external policy.
        if (signature is null)
        {
            return (SkillVerificationState.Unverified, "no trusted signature or exact external allowlist");
        }

        if (!policy.TrustedSignerPublicKeys.TryGetValue(signature.SignerId, out var publicKeyPem))
        {
            return (SkillVerificationState.Unverified, "signature signer is not trusted by external policy");
        }

        // Verify the declared digest with the trusted key and explicit DER signature format.
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        var digestBytes = Convert.FromHexString(digest);
        var signatureBytes = Convert.FromBase64String(signature.Signature);
        var valid = key.VerifyHash(
            digestBytes,
            signatureBytes,
            DSASignatureFormat.Rfc3279DerSequence);
        return valid
            ? (SkillVerificationState.SignedTrusted, "detached signature matched trusted signer")
            : (SkillVerificationState.Invalid, "detached signature is invalid");
    }
}
