namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Xunit;

public static partial class MemoryTypeCommandTests
{
    [Fact]
    public static async Task Automatic_history_clear_requires_confirmation_and_preserves_ordinary_memories()
    {
        // Arrange two clear requests: No first, then an explicit Yes.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var dispatcher = new MemoryDispatcher(1);
        var operations = new AutomaticHistoryOperations();
        var surface = new RecordingSurface(["/memory automatic", "/memory automatic clear", "/memory automatic clear", "/quit"]);
        surface.Selections.Enqueue(0);
        surface.Selections.Enqueue(1);
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new EmptyProjectionStore()), events, surface, automaticMemoryHistory: operations);

        // Act through the real command parser without I/O or a model run.
        await coordinator.RunAsync("memory-command-fixture", requestedTrust: RepositoryTrustLevel.UntrustedInspection, repositoryConfigurationDirectoryExistedAtStartup: true, cancellationToken: ct);

        // Assert cancelled clear does not write, and history does not use ordinary mutation commands.
        Assert.Equal(1, operations.Reads);
        Assert.Equal(1, operations.Clears);
        Assert.Equal(RepositoryIdentity.Create("memory-command-fixture"), operations.RepositoryIdentity);
        Assert.Contains("Stored conclusion", surface.Output, StringComparison.Ordinal);
        Assert.Contains("Automatic history clear cancelled.", surface.Output, StringComparison.Ordinal);
        Assert.Contains("Automatic history cleared.", surface.Output, StringComparison.Ordinal);
        Assert.Single(dispatcher.Entries);
        Assert.Empty(dispatcher.Commands.OfType<RememberRepositoryMemoryCommand>());
        Assert.Empty(dispatcher.Commands.OfType<ForgetRepositoryMemoryCommand>());
        Assert.Empty(dispatcher.Commands.OfType<SubmitRequestCommand>());
    }

    private sealed class AutomaticHistoryOperations : IAutomaticMemoryHistoryOperations
    {
        internal int Reads { get; private set; }

        internal int Clears { get; private set; }

        internal string? RepositoryIdentity { get; private set; }

        public Task<AutomaticMemoryHistorySnapshot> LoadAsync(string repositoryIdentity, AutomaticHistoryCursor? cursor, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RepositoryIdentity = repositoryIdentity;
            Reads++;
            return Task.FromResult(new AutomaticMemoryHistorySnapshot(false, [new(repositoryIdentity, "session", "turn", DateTimeOffset.UnixEpoch, "model", "v1", ManagedRepositoryMemoryKind.Decision, "Stored conclusion", [])]));
        }

        public Task ClearAsync(string repositoryIdentity, bool confirmed, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(confirmed);
            Assert.Equal(RepositoryIdentity, repositoryIdentity);
            Clears++;
            return Task.CompletedTask;
        }
    }
}
