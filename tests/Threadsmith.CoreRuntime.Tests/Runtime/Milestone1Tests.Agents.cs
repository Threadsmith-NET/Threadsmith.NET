namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Models;
using Xunit;

public static partial class Milestone1Tests
{
    /// <summary>Management forms use package commands while bare and GUID forms remain live-run commands.</summary>
    [Fact]
    public static async Task AgentsModal_UsesSharedCommandsAndKeepsRunFormsDistinct()
    {
        var manager = new DialogAgentHandler();
        await using var harness = await SessionHarness.CreateAsync(new ScriptedSession(), additionalHandlers: [manager]);
        var runId = Guid.NewGuid();
        var commands = new List<string> { "/agents", $"/agents {runId}", $"/agents {runId} cancel", $"/agents {runId} cancel-child {Guid.NewGuid()}", "/agents verify", "/agents manage extra", "/agents not-a-guid" };
        foreach (var id in new[] { "verify", "enable", "disable", "manage" })
        {
            commands.AddRange([$"/agents verify {id}", $"/agents enable {id}", $"/agents disable {id}"]);
        }

        commands.AddRange(["/agents manage", "/quit"]);
        var surface = new ToggleInteractionSurface(commands);
        var dialogs = 0;
        surface.Manage = async (request, change, action, token) =>
        {
            dialogs++;
            Assert.True(request.AllowGroupActions);
            Assert.Equal(4, manager.Verifications.Count);
            Assert.Equal(8, manager.Changes.Count);
            Assert.All(request.Options, option => Assert.Single(option.GroupPath));
            var entry = Assert.Single(request.Options, option => option.Label.Contains("(manage)", StringComparison.Ordinal));
            Assert.False(entry.Enabled);
            Assert.False((await action(entry.Id, "verify", token)).Enabled);
            Assert.True((await change(entry.Id, true, token)).Enabled);
            Assert.NotNull(manager.Expected);
            Assert.All(manager.ListQueries.Skip(1), id => Assert.Equal(new AgentId("manage"), id));

            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            await cancelled.CancelAsync();
            var reconciled = await action(entry.Id, "verify", cancelled.Token);
            Assert.True(reconciled.Enabled);
            Assert.Contains("cancelled", reconciled.Reason, StringComparison.Ordinal);
            Assert.False((await change(entry.Id, false, token)).Enabled);

            manager.Replace();
            var count = manager.Changes.Count;
            var stale = await change(entry.Id, true, token);
            Assert.True(stale.UpdatedOption!.Locked);
            Assert.False(stale.Enabled);
            Assert.Equal(count, manager.Changes.Count);
        };
        var coordinator = new InteractionCoordinator(new InteractionPresenter(harness.Dispatcher, harness.Projections), harness.EventStream, surface);

        await coordinator.RunAsync().WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, dialogs);
        Assert.Equal(new[] { "inspect", "cancel", "cancel-child" }, manager.RunCommands);
        Assert.Equal(new[] { "verify", "enable", "disable", "manage", "manage" }, manager.Verifications);
        Assert.Equal(10, manager.Changes.Count);
        var text = string.Concat(surface.Batches.SelectMany(batch => batch.Items).OfType<PresentationTextItem>().SelectMany(item => item.Segments).Select(segment => segment.Text));
        Assert.Contains("Usage: /agents", text, StringComparison.Ordinal);
    }

    private sealed class DialogAgentHandler :
        ICommandHandler<ListAgentsCommand, IReadOnlyList<AgentCatalogCandidate>>,
        ICommandHandler<VerifyAgentCommand, AgentCatalogCandidate>,
        ICommandHandler<SetAgentEnabledCommand, AgentCatalogCandidate>,
        ICommandHandler<GetDelegationCommand, DelegationCheckpoint?>,
        ICommandHandler<CancelDelegationCommand, bool>,
        ICommandHandler<CancelAgentAssignmentCommand, bool>
    {
        private readonly Dictionary<string, AgentCatalogCandidate> _candidates = new[] { "verify", "enable", "disable", "manage" }.ToDictionary(
            id => id,
            id => new AgentCatalogCandidate
            {
                AgentId = new(id), Identity = new(new(id), "test." + id, "1.0.0", new("sha256", new string('a', 64)), "test"),
                DisplayName = id, Provenance = new() { Scope = SkillScope.User, Source = "user:agents", PackageRoot = "/agents/" + id, DiscoveredAt = DateTimeOffset.UnixEpoch },
                Selectable = true, Reason = "Verify and explicitly enable this package.",
            },
            StringComparer.Ordinal);

        internal List<string> Verifications { get; } = [];

        internal List<string> RunCommands { get; } = [];

        internal List<bool> Changes { get; } = [];

        internal List<AgentId?> ListQueries { get; } = [];

        internal AgentCatalogCandidate? Expected { get; private set; }

        public Task<DelegationCheckpoint?> HandleAsync(GetDelegationCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunCommands.Add("inspect");
            return Task.FromResult<DelegationCheckpoint?>(null);
        }

        public Task<bool> HandleAsync(CancelDelegationCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunCommands.Add("cancel");
            return Task.FromResult(false);
        }

        public Task<bool> HandleAsync(CancelAgentAssignmentCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunCommands.Add("cancel-child");
            return Task.FromResult(false);
        }

        public Task<IReadOnlyList<AgentCatalogCandidate>> HandleAsync(ListAgentsCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListQueries.Add(command.AgentId);
            return Task.FromResult<IReadOnlyList<AgentCatalogCandidate>>(_candidates.Values.Where(candidate => command.AgentId is null || candidate.AgentId == command.AgentId).ToArray());
        }

        public Task<AgentCatalogCandidate> HandleAsync(VerifyAgentCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Verifications.Add(command.AgentId.Value);
            Expected = command.Expected;
            return Task.FromResult(_candidates[command.AgentId.Value]);
        }

        public Task<AgentCatalogCandidate> HandleAsync(SetAgentEnabledCommand command, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Changes.Add(command.Enabled);
            Expected = command.Expected;
            var candidate = _candidates[command.AgentId.Value] with { Enabled = command.Enabled };
            _candidates[command.AgentId.Value] = candidate;
            return Task.FromResult(candidate);
        }

        internal void Replace()
        {
            var candidate = _candidates["manage"];
            _candidates["manage"] = candidate with { Identity = candidate.Identity! with { Version = "2.0.0" } };
        }
    }
}
