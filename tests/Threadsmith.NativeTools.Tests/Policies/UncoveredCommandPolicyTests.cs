namespace Threadsmith.NativeTools.Tests.Policies;

using System.Collections.Immutable;
using Threadsmith.Policies.Contracts;
using Threadsmith.Policies.Evaluation;
using Xunit;

public static class UncoveredCommandPolicyTests
{
    [Fact]
    public static void UncoveredApprovalIsOptInForIsolatedSnapshotsAndNeverOffersAlways()
    {
        var snapshot = Compile();
        Assert.Equal(PolicyReasons.Unmatched, TestPolicyEvaluation.Evaluate(snapshot, Facts()).ReasonCode);

        var decision = TestPolicyEvaluation.Evaluate(snapshot with { AlwaysAskForUncoveredCommands = true }, Facts());
        Assert.True(decision.IsAllowed);
        Assert.True(decision.RequiresApproval);
        Assert.Equal(PolicyOutcome.ApprovalRequiredSession, decision.Outcome);
        Assert.Equal([PolicyApprovalChoice.Once, PolicyApprovalChoice.Session, PolicyApprovalChoice.Deny], decision.Choices);
        Assert.Empty(decision.RuleIds);
        Assert.NotEmpty(decision.RuleFingerprint);
    }

    [Theory]
    [InlineData(PolicyOutcome.Allow)]
    [InlineData(PolicyOutcome.AlwaysDeny)]
    [InlineData(PolicyOutcome.ApprovalRequired)]
    public static void MatchingOrdinaryOutcomeIsUnchanged(PolicyOutcome outcome)
    {
        var snapshot = Compile([Rule("ordinary", outcome)]) with { AlwaysAskForUncoveredCommands = true };
        var decision = TestPolicyEvaluation.Evaluate(snapshot, Facts());
        Assert.Equal(outcome, decision.Outcome);
        Assert.Equal(PolicyEvaluator.Choices(outcome), decision.Choices);
    }

    [Fact]
    public static void ConflictsAndArgumentDenialsAreNotRescued()
    {
        var first = Rule("first", PolicyOutcome.Allow);
        var conflict = Compile([first, Rule("second", PolicyOutcome.AlwaysDeny)]) with { AlwaysAskForUncoveredCommands = true };
        Assert.Equal(PolicyReasons.Conflict, TestPolicyEvaluation.Evaluate(conflict, Facts()).ReasonCode);

        var denied = Compile([first with { DenyArgumentsMatching = ["blocked"] }]) with { AlwaysAskForUncoveredCommands = true };
        var decision = TestPolicyEvaluation.Evaluate(denied, Facts("blocked"));
        Assert.False(decision.IsAllowed);
        Assert.Equal(PolicyReasons.ExplicitDenial, decision.ReasonCode);
        Assert.Empty(decision.Choices);
    }

    [Theory]
    [InlineData(PolicyOutcome.Allow, PolicyOutcome.ApprovalRequiredSession)]
    [InlineData(PolicyOutcome.ApprovalAlwaysRequired, PolicyOutcome.ApprovalAlwaysRequired)]
    [InlineData(PolicyOutcome.AlwaysDeny, PolicyOutcome.AlwaysDeny)]
    public static void MachineConstraintsStillTightenUncoveredApproval(PolicyOutcome constraint, PolicyOutcome expected)
    {
        var snapshot = Compile(enforced: [Rule("machine", constraint)], closed: true) with { AlwaysAskForUncoveredCommands = true };
        var decision = TestPolicyEvaluation.Evaluate(snapshot, Facts());
        Assert.Equal(expected, decision.Outcome);
        Assert.Equal(expected != PolicyOutcome.AlwaysDeny, decision.IsAllowed);
        Assert.Equal(PolicyEvaluator.Choices(expected), decision.Choices);
        Assert.Contains("machine", decision.RuleIds);
    }

    [Fact]
    public static void ClosedSetAndEnforcedArgumentDenialStillBlockUncoveredActions()
    {
        var closed = Compile(closed: true) with { AlwaysAskForUncoveredCommands = true };
        Assert.Equal(PolicyReasons.ClosedSet, TestPolicyEvaluation.Evaluate(closed, Facts()).ReasonCode);

        var denied = Compile(enforced: [Rule("machine", PolicyOutcome.Allow) with { DenyArgumentsMatching = ["blocked"] }]) with { AlwaysAskForUncoveredCommands = true };
        var decision = TestPolicyEvaluation.Evaluate(denied, Facts("blocked"));
        Assert.False(decision.IsAllowed);
        Assert.Equal(PolicyReasons.ExplicitDenial, decision.ReasonCode);
        Assert.Empty(decision.Choices);
    }

    [Fact]
    public static void InvalidFactsAndProfileMismatchNeverPrompt()
    {
        var snapshot = Compile() with { AlwaysAskForUncoveredCommands = true };
        Assert.Equal(PolicyReasons.AnalysisError, TestPolicyEvaluation.Evaluate(snapshot, Facts() with { WorkingDirectory = "relative" }).ReasonCode);
        Assert.Equal(PolicyReasons.ProfileMismatch, TestPolicyEvaluation.Evaluate(snapshot, Facts() with { Shell = "zsh" }).ReasonCode);
    }

    private static PolicySnapshot Compile(ImmutableArray<PolicyRule> rules = default, ImmutableArray<PolicyRule> enforced = default, bool closed = false)
    {
        var profile = new PolicyProfile
        {
            Rules = rules.IsDefault ? [] : rules,
            Enforced = enforced.IsDefault ? [] : enforced,
            RequireEnforcedMatch = closed,
        };
        var machine = new PolicyDocument
        {
            Platforms = ImmutableDictionary<string, PolicyProfile>.Empty.Add("linux", new PolicyProfile
            {
                Shells = ImmutableDictionary<string, PolicyProfile>.Empty.Add("bash", profile),
            }),
        };
        return PolicyCompiler.Compile(new PolicyDocument(), machine, null, "linux", "bash");
    }

    private static PolicyRule Rule(string id, PolicyOutcome outcome) => new()
    {
        Id = id,
        Policy = outcome,
        Matchers = [new PolicyMatcher { Type = PolicyMatcherType.Executable, Value = "git" }],
    };

    private static CommandFacts Facts(params string[] arguments) => new("linux", "bash", "git", Path.GetFullPath("git"), "external", [.. arguments], Path.GetFullPath("."));
}
