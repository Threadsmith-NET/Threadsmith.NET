namespace Threadsmith.NativeTools.Tests.NativeTools;

using Threadsmith.Core;
using Xunit;

public sealed class CodeExploreQueryIntentPolicyTests
{
    [Fact]
    public void LoggedBehaviorQuestionSelectsFlowWithoutConsumingSubjectNames()
    {
        // Arrange.
        const string query = "How does code_explore handle a query from the tool entry point to C# exploration and result assembly?";

        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert: only the matched behavior and route syntax is excluded from subject matching.
        Assert.Equal(CodeExploreRelationshipIntent.Flow, analysis.Intent);
        Assert.True(analysis.ConsumedTerms.SetEquals(["handle", "from", "to"]));
        Assert.DoesNotContain("code_explore", analysis.ConsumedTerms);
        Assert.DoesNotContain("entry", analysis.ConsumedTerms);
        Assert.DoesNotContain("exploration", analysis.ConsumedTerms);
        Assert.DoesNotContain("assembly", analysis.ConsumedTerms);
    }

    [Theory]
    [InlineData("How does OrderService process an order from checkout to persistence?", "process")]
    [InlineData("How does an event reach the consumer from ingress to dispatch?", "reach")]
    [InlineData("How does cancellation propagate from the endpoint to the worker?", "propagate")]
    [InlineData("How does a request pass through middleware from ingress to dispatch?", "pass")]
    [InlineData("How does a message travel from producer to consumer?", "travel")]
    [InlineData("What happens as Worker handles a request from admission to completion?", "handles")]
    public void DirectionalBehaviorVocabularyAppliesToOtherSubjects(string query, string behavior)
    {
        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Equal(CodeExploreRelationshipIntent.Flow, analysis.Intent);
        Assert.Contains(behavior, analysis.ConsumedTerms);
        Assert.Contains("from", analysis.ConsumedTerms);
        Assert.Contains("to", analysis.ConsumedTerms);
        Assert.DoesNotContain("consumer", analysis.ConsumedTerms);
    }

    [Theory]
    [InlineData("How does a request pass through middleware to the worker?")]
    [InlineData("How does a request travel from ingress through the dispatcher?")]
    public void OrderedRouteCanIncludeThrough(string query)
    {
        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Equal(CodeExploreRelationshipIntent.Flow, analysis.Intent);
        Assert.Contains("through", analysis.ConsumedTerms);
        Assert.DoesNotContain("middleware", analysis.ConsumedTerms);
        Assert.DoesNotContain("dispatcher", analysis.ConsumedTerms);
    }

    [Theory]
    [InlineData("How does data move from JSON to XML?")]
    [InlineData("How does JSON convert from text to an object?")]
    [InlineData("How does a formatter process conversion from JSON to XML?")]
    [InlineData("How does a service handle migration from the old API to the new API?")]
    [InlineData("How does a translator process translation from C# to Java?")]
    // Capability and tool-choice requests must keep automatic intent unset.
    [InlineData("How can code_explore handle a query from entry to result assembly?")]
    [InlineData("How should Worker process a query from entry to completion?")]
    [InlineData("How do I process a query from entry to completion?")]
    [InlineData("Explain how to identify which tool to use to process a query from entry to completion.")]
    // A behavior word alone, reversed routes, and empty endpoints are not sufficient.
    [InlineData("How does Worker handle a query?")]
    [InlineData("How does Worker handle a query to completion from admission?")]
    [InlineData("How does Worker handle a query from to completion?")]
    [InlineData("How does Worker handle a query from admission to?")]
    public void NonDirectionalOrExcludedQuestionsDoNotSelectFlow(string query)
    {
        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Null(analysis.Intent);
        Assert.Empty(analysis.ConsumedTerms);
    }

    [Fact]
    public void ImpactKeepsPriorityOverDirectionalBehavior()
    {
        // Arrange.
        const string query = "How are downstream tests affected when Worker handles a query from admission to completion?";

        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Equal(CodeExploreRelationshipIntent.Impact, analysis.Intent);
        Assert.Contains("affected", analysis.ConsumedTerms);
        Assert.DoesNotContain("handles", analysis.ConsumedTerms);
    }

    [Fact]
    public void ExplicitTraceKeepsPriorityOverImpactAndDirectionalBehavior()
    {
        // Arrange.
        const string query = "Trace how Worker handles a query from admission to completion and which tests are affected.";

        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Equal(CodeExploreRelationshipIntent.Flow, analysis.Intent);
        Assert.Contains("trace", analysis.ConsumedTerms);
        Assert.DoesNotContain("handles", analysis.ConsumedTerms);
        Assert.DoesNotContain("affected", analysis.ConsumedTerms);
    }

    [Theory]
    [InlineData("How does Worker invoke Save?", CodeExploreRelationshipIntent.Flow)]
    [InlineData("Which tool to call to inspect Worker?", null)]
    public void InvocationFlowKeepsTheExistingCapabilityGate(string query, CodeExploreRelationshipIntent? expectedIntent)
    {
        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query);

        // Assert.
        Assert.Equal(expectedIntent, analysis.Intent);
    }

    [Theory]
    [InlineData("How does Worker handle a query from admission to completion?", CodeExploreRelationshipIntent.Impact)]
    [InlineData("How can Worker handle migration from the old API to the new API?", CodeExploreRelationshipIntent.Flow)]
    public void ForcedIntentOverridesDetectedOrExcludedBehavior(string query, CodeExploreRelationshipIntent forcedIntent)
    {
        // Act.
        var analysis = CodeExploreQueryIntentPolicy.Analyze(query, forcedIntent);

        // Assert.
        Assert.Equal(forcedIntent, analysis.Intent);
    }
}
