namespace Threadsmith.Policies.Evaluation;

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Threadsmith.Policies.Configuration;
using Threadsmith.Policies.Contracts;
using Threadsmith.Policies.Matching;

/// <summary>Resolves one action through ordinary rules, explicit exceptions and machine constraints.</summary>
public static class PolicyEvaluator
{
    private static readonly PolicyMatcherCatalog DefaultMatcher = new();

    /// <summary>Evaluates a compiled snapshot. Matching errors deny rather than selecting a broader rule.</summary>
    public static PolicyDecision Evaluate(PolicySnapshot snapshot, CommandFacts facts, IPolicyMatcher? matcher = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(facts);
        matcher ??= DefaultMatcher;

        // Keep matching and rule resolution inside the fail-closed boundary.
        try
        {
            if (facts.Platform != snapshot.Platform || facts.Shell != snapshot.Shell)
            {
                return Denied(PolicyReasons.ProfileMismatch);
            }

            // Match validated facts against ordinary rules and machine constraints, checking argument denials first.
            _ = PolicyMatcherCatalog.ValidateFacts(facts);
            var plan = PolicyEvaluationPlan.For(snapshot);
            var matching = plan.Ordinary(facts).Where(rule => MatchesValidated(matcher, rule.Matchers, facts)).ToArray();
            var constraints = plan.Enforced(facts).Where(rule => MatchesValidated(matcher, rule.Matchers, facts)).ToArray();
            var arguments = string.Join(' ', facts.Arguments);
            var argumentDenials = matching.Concat(constraints).Where(rule => matcher.DeniesArguments(rule, arguments)).ToArray();
            if (argumentDenials.Length > 0)
            {
                return new PolicyDecision(
                    false,
                    false,
                    PolicyReasons.ExplicitDenial,
                    PolicyOutcome.AlwaysDeny,
                    [.. argumentDenials.Select(rule => rule.Id).Order(StringComparer.Ordinal)],
                    string.Empty,
                    []);
            }

            return ResolveMatches(snapshot, matching, constraints);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or RegexMatchTimeoutException or NotSupportedException)
        {
            return Denied(PolicyReasons.AnalysisError);
        }
    }

    /// <summary>Returns the exact host-permitted choices for an outcome.</summary>
    public static ImmutableArray<PolicyApprovalChoice> Choices(PolicyOutcome outcome)
    {
        return outcome switch
        {
            PolicyOutcome.ApprovalAlwaysRequired => [PolicyApprovalChoice.Once, PolicyApprovalChoice.Deny],
            PolicyOutcome.ApprovalRequiredSession => [PolicyApprovalChoice.Once, PolicyApprovalChoice.Session, PolicyApprovalChoice.Deny],
            PolicyOutcome.ApprovalRequired => [PolicyApprovalChoice.Once, PolicyApprovalChoice.Session, PolicyApprovalChoice.Always, PolicyApprovalChoice.Deny],
            _ => [],
        };
    }

    private static PolicyDecision ResolveMatches(PolicySnapshot snapshot, PolicyRule[] matching, PolicyRule[] constraints)
    {
        // Remove explicitly overridden ordinary rules before checking agreement.
        var remaining = matching;
        if (matching.Any(rule => !rule.Overrides.IsEmpty))
        {
            var replaced = matching.SelectMany(rule => rule.Overrides).ToHashSet(StringComparer.Ordinal);
            remaining = [.. matching.Where(rule => !replaced.Contains(rule.Id))];
        }

        // Require ordinary permission or uncovered approval, agreement, and any mandatory machine match.
        if (remaining.Length == 0 && (!snapshot.AlwaysAskForUncoveredCommands || matching.Length != 0))
        {
            return Denied(PolicyReasons.Unmatched);
        }

        if (remaining.Any(rule => rule.Policy != remaining[0].Policy))
        {
            return Denied(PolicyReasons.Conflict);
        }

        if (snapshot.RequireEnforcedMatch && constraints.Length == 0)
        {
            return Denied(PolicyReasons.ClosedSet);
        }

        return CreateMatchedDecision(snapshot, remaining, constraints);
    }

    private static PolicyDecision CreateMatchedDecision(PolicySnapshot snapshot, PolicyRule[] remaining, PolicyRule[] constraints)
    {
        // Machine constraints can only tighten the ordinary or uncovered outcome.
        var outcome = constraints.Aggregate(
            remaining.Length == 0 ? PolicyOutcome.ApprovalRequiredSession : remaining[0].Policy,
            static (current, constraint) => Rank(constraint.Policy) > Rank(current) ? constraint.Policy : current);

        // Bind the decision identity and approval choices to the final rules and outcome.
        ImmutableArray<string> ids = [.. remaining.Concat(constraints).Select(rule => rule.Id).Order(StringComparer.Ordinal)];
        var fingerprint = PolicyJson.Fingerprint(new { snapshot.Fingerprint, ids, outcome });
        var choices = Choices(outcome);

        return new PolicyDecision(
            outcome != PolicyOutcome.AlwaysDeny,
            outcome is not (PolicyOutcome.Allow or PolicyOutcome.AlwaysDeny),
            outcome == PolicyOutcome.AlwaysDeny ? PolicyReasons.ExplicitDenial : PolicyReasons.Matched,
            outcome,
            ids,
            fingerprint,
            choices);
    }

    private static bool MatchesValidated(IPolicyMatcher matcher, ImmutableArray<PolicyMatcher> nodes, CommandFacts facts)
    {
        return matcher is PolicyMatcherCatalog catalog ? catalog.MatchesValidated(nodes, facts) : matcher.Matches(nodes, facts);
    }

    private static int Rank(PolicyOutcome outcome)
    {
        return outcome switch
        {
            PolicyOutcome.AlwaysDeny => 4,
            PolicyOutcome.ApprovalAlwaysRequired => 3,
            PolicyOutcome.ApprovalRequiredSession => 2,
            PolicyOutcome.ApprovalRequired => 1,
            _ => 0,
        };
    }

    private static PolicyDecision Denied(string reason)
    {
        return new(false, false, reason, null, [], string.Empty, []);
    }
}
