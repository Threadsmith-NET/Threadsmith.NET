namespace Threadsmith.Architecture.Tests.Architecture;

using System.Text.Json;
using Microsoft.Extensions.Configuration.Memory;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Policies.Contracts;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed partial class SecurityPolicyConfigurationTests
{
    /// <summary>The live default enables approval and setting changes invalidate authority identity.</summary>
    [Fact]
    public void UncoveredCommandsDefaultToApprovalAndSettingChangesAuthorityFingerprint()
    {
        var enabled = Load();
        Assert.NotEmpty(enabled.CommandPolicies);
        Assert.All(enabled.CommandPolicies.Values, snapshot => Assert.True(snapshot.AlwaysAskForUncoveredCommands));

        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":false}}}""");
        var disabled = Load();
        Assert.NotEqual(enabled.Fingerprint, disabled.Fingerprint);
        Assert.All(disabled.CommandPolicies.Values, snapshot =>
        {
            Assert.False(snapshot.AlwaysAskForUncoveredCommands);
            Assert.NotEqual(enabled.CommandPolicies[snapshot.Shell].Fingerprint, snapshot.Fingerprint);
        });
        Assert.Equal(disabled.Fingerprint, Load().Fingerprint);
    }

    /// <summary>User defaults override ordinary machine values but cannot widen machine restrictions.</summary>
    [Theory]
    [InlineData("""{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":false}}}""", "{}", false)]
    [InlineData("""{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":false}}}""", """{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":true}}}""", true)]
    [InlineData("""{"enforced":{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":false}}}}""", """{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":true}}}""", false)]
    [InlineData("""{"enforced":{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":true}}}}""", """{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":false}}}""", false)]
    public void UncoveredCommandsRespectTrustedPrecedenceAndMachineRestrictions(string machine, string user, bool expected)
    {
        File.WriteAllText(_paths.MachineConfiguration, machine);
        File.WriteAllText(_paths.UserConfiguration, user);
        Assert.All(Load().CommandPolicies.Values, snapshot => Assert.Equal(expected, snapshot.AlwaysAskForUncoveredCommands));
    }

    /// <summary>Repository-owned sources cannot define fallback authority.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UncoveredCommandsRejectRepositoryAndSessionAuthority(bool session)
    {
        File.WriteAllText(session ? _paths.SessionConfiguration : _paths.RepositoryConfiguration, """{"tools":{"runProcess":{"alwaysAskForUncoveredCommands":true}}}""");
        Assert.Throws<InvalidDataException>(Load);
    }

    /// <summary>Explicit invalid values cannot silently select the permissive default.</summary>
    [Theory]
    [InlineData("\"false\"")]
    [InlineData("null")]
    public void UncoveredCommandsRequireJsonBoolean(string value)
    {
        File.WriteAllText(_paths.UserConfiguration, "{\"tools\":{\"runProcess\":{\"alwaysAskForUncoveredCommands\":" + value + "}}}");
        Assert.Throws<InvalidDataException>(Load);
    }

    /// <summary>Launch overrides cannot supply this machine/user-only permission.</summary>
    [Fact]
    public void UncoveredCommandsRejectLaunchAndCliAuthority()
    {
        var source = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["tools:runProcess:alwaysAskForUncoveredCommands"] = "true" },
        };
        Assert.Throws<InvalidDataException>(() => SecurityPolicyConfigurationLoader.Load(_paths, Guid.NewGuid(), 1, source));
        Assert.Throws<InvalidDataException>(() => ConfigurationBootstrap.Build(["--set:tools:runProcess:alwaysAskForUncoveredCommands=true"], _paths));
    }

    /// <summary>Once is consumed and session consent applies only to the exact invocation.</summary>
    [Theory]
    [InlineData(PolicyApprovalChoice.Once, 2, false)]
    [InlineData(PolicyApprovalChoice.Session, 1, true)]
    public async Task UncoveredCommandsUseExactOnceAndSessionGrants(PolicyApprovalChoice choice, int repeatPrompts, bool repeatAllowed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (binding, shell) = CreateUncoveredCommandBinding();
        var approvals = new CommandPolicyCoordinator();
        var prompts = 0;
        using var handler = approvals.Attach((request, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal([PolicyApprovalChoice.Once, PolicyApprovalChoice.Session, PolicyApprovalChoice.Deny], request.Choices);
            return Task.FromResult(new PolicyApprovalResponse(request.RequestId, ++prompts == 1 ? choice : PolicyApprovalChoice.Deny));
        });
        await using var events = new DomainEventStream();
        var runtime = CreateApprovalRuntime(binding, approvals, events, shell);
        var request = UncoveredInvocation(runtime.Context, "dotnet --version");

        Assert.True((await runtime.Pipeline.InvokeAsync(request, ct)).Succeeded);
        Assert.Equal(repeatAllowed, (await runtime.Pipeline.InvokeAsync(request, ct)).Succeeded);
        Assert.Equal(repeatPrompts, prompts);
        Assert.Equal(repeatAllowed ? 2 : 1, runtime.Manager.Launches);

        // Changing only the arguments must require new consent even after a session grant.
        var changed = request with { ArgumentsJson = JsonSerializer.Serialize(new RunProcessInput { Command = "dotnet --info" }) };
        Assert.False((await runtime.Pipeline.InvokeAsync(changed, ct)).Succeeded);
        Assert.Equal(repeatPrompts + 1, prompts);
        Assert.Equal(repeatAllowed ? 2 : 1, runtime.Manager.Launches);
    }

    /// <summary>An absent handler and an explicit Deny both prevent launch.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncoveredCommandsNeverLaunchWithoutConsent(bool attachHandler)
    {
        var (binding, shell) = CreateUncoveredCommandBinding();
        var approvals = new CommandPolicyCoordinator();
        var prompts = 0;
        using var handler = attachHandler
            ? approvals.Attach((request, token) =>
            {
                token.ThrowIfCancellationRequested();
                prompts++;
                return Task.FromResult(new PolicyApprovalResponse(request.RequestId, PolicyApprovalChoice.Deny));
            })
            : null;
        await using var events = new DomainEventStream();
        var runtime = CreateApprovalRuntime(binding, approvals, events, shell);

        Assert.False((await runtime.Pipeline.InvokeAsync(UncoveredInvocation(runtime.Context, "dotnet --version"), TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(attachHandler ? 1 : 0, prompts);
        Assert.Equal(0, runtime.Manager.Launches);
    }

    /// <summary>One compound approval covers admitted actions, while any denial prevents all effects.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncoveredCommandsRequireEveryActionToPassBeforePromptOrLaunch(bool explicitDenial)
    {
        var (binding, shell) = CreateUncoveredCommandBinding();
        var approvals = new CommandPolicyCoordinator();
        var prompts = 0;
        using var handler = approvals.Attach((request, token) =>
        {
            token.ThrowIfCancellationRequested();
            prompts++;
            Assert.Equal([PolicyApprovalChoice.Once, PolicyApprovalChoice.Session, PolicyApprovalChoice.Deny], request.Choices);
            return Task.FromResult(new PolicyApprovalResponse(request.RequestId, PolicyApprovalChoice.Once));
        });
        await using var events = new DomainEventStream();
        var runtime = CreateApprovalRuntime(binding, approvals, events, shell);
        var command = explicitDenial ? "dotnet --version && git --exec=status" : "dotnet --version && git status";

        Assert.Equal(!explicitDenial, (await runtime.Pipeline.InvokeAsync(UncoveredInvocation(runtime.Context, command), TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(explicitDenial ? 0 : 1, prompts);
        Assert.Equal(explicitDenial ? 0 : 1, runtime.Manager.Launches);
    }

    /// <summary>User-owned per-repository permissions cannot override the global-only preference.</summary>
    [Fact]
    public async Task UncoveredCommandsRejectPerRepositoryUserAuthority()
    {
        var store = new RepositoryPermissionStore(_paths.UserConfiguration);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync(
            _paths.RepositoryRoot,
            "tools:runProcess:alwaysAskForUncoveredCommands",
            System.Text.Json.Nodes.JsonValue.Create(true),
            TestContext.Current.CancellationToken));
        Assert.False(store.Read(_paths.RepositoryRoot).Exists);
    }

    private (SessionPolicyBinding Binding, string Shell) CreateUncoveredCommandBinding()
    {
        // Make an installed executable uncovered without relying on arbitrary machine software.
        File.WriteAllText(_paths.UserConfiguration, """{"tools":{"runProcess":{"commandPolicy":{"schemaVersion":1,"common":{"disabledRuleIds":["dotnet-standard"]}}}}}""");
        var policy = Load();
        var shell = OperatingSystem.IsWindows() ? CommandPolicyNames.Cmd : CommandPolicyNames.Sh;
        var binding = new SessionPolicyBinding();
        binding.Publish(policy with { AllowedExecutables = [shell] });
        return (binding, shell);
    }

    private static ToolInvocationRequest UncoveredInvocation(ToolInvocationContext context, string command) => new()
    {
        SessionId = SessionId.New(),
        RunId = RunId.New(),
        ToolId = "run_process",
        ArgumentsJson = JsonSerializer.Serialize(new RunProcessInput { Command = command }),
        Context = context,
    };
}
