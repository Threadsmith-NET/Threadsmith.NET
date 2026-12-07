namespace Threadsmith.CoreRuntime.Tests.ParallelAgents;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Execution;
using Xunit;

/// <summary>Checks the public role names and compatibility of existing delegation input.</summary>
public sealed class DelegateAgentRoleContractTests
{
    /// <summary>Older tool callers continue to create Explorer assignments.</summary>
    [Fact]
    public void Deserialize_MissingRole_DefaultsToExplorer()
    {
        var input = JsonSerializer.Deserialize<DelegateAgentsInput>(
            """{"agents":[{"task":"Inspect source.","context":"src/A.cs","toolAccess":"inherit"}]}""");

        Assert.NotNull(input);
        Assert.Equal(AgentRole.Explorer, Assert.Single(input.Agents).Role);
    }

    /// <summary>Numeric JSON cannot be interpreted as a selector or an enum ordinal.</summary>
    [Fact]
    public void Deserialize_NumericRole_RejectsBeforeExecution()
    {
        const string input = """{"agents":[{"role":0,"task":"Inspect source.","context":"src/A.cs","toolAccess":"readOnly"}]}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DelegateAgentsInput>(input));
    }

    /// <summary>A custom ID remains case-sensitive and uses the ordinary host classification.</summary>
    [Fact]
    public void Deserialize_CustomSelector_PreservesIdentitySeparatelyFromRole()
    {
        const string input = """{"agents":[{"role":"Custom.Auditor","task":"Inspect source.","context":"src/A.cs","toolAccess":"readOnly"}]}""";
        var request = Assert.Single(JsonSerializer.Deserialize<DelegateAgentsInput>(input)!.Agents);
        Assert.Equal("Custom.Auditor", request.AgentId);
        Assert.Equal(AgentRole.Explorer, request.Role);
    }
}
