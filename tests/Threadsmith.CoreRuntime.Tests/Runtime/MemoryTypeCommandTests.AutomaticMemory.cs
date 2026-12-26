namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Xunit;

/// <content>Tests automatic history commands without changing ordinary repository memories.</content>
public static partial class MemoryTypeCommandTests
{
    /// <summary>Checks that clearing automatic history requires confirmation and leaves ordinary memories unchanged.</summary>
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

    /// <summary>Item operations route through the automatic history host on the selected page.</summary>
    [Fact]
    public static async Task Automatic_modal_changes_the_selected_history_entry_without_ordinary_mutations()
    {
        // Arrange the real slash-command coordinator with retained history and one ordinary entry.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var dispatcher = new MemoryDispatcher(1);
        var operations = new AutomaticHistoryOperations();
        var surface = new AutomaticHistoryBrowser();
        var coordinator = new InteractionCoordinator(new InteractionPresenter(dispatcher, new EmptyProjectionStore()), events, surface, automaticMemoryHistory: operations);

        // Act through the supplied modal callbacks on a non-initial page.
        const string repository = "memory-command-fixture";
        await coordinator.RunAsync(repository, requestedTrust: RepositoryTrustLevel.UntrustedInspection, repositoryConfigurationDirectoryExistedAtStartup: true, cancellationToken: ct);

        // Assert item changes use the original repository and page without invoking the ordinary or clear-all path.
        Assert.Equal(RepositoryIdentity.Create(repository), operations.RepositoryIdentity);
        Assert.Equal(2, operations.Changes);
        Assert.Equal(4, operations.Reads);
        Assert.Equal(0, operations.Clears);
        Assert.Single(dispatcher.Entries);
        Assert.Empty(dispatcher.Commands.OfType<UpdateRepositoryMemoryCommand>());
        Assert.Empty(dispatcher.Commands.OfType<ForgetRepositoryMemoryCommand>());
    }

    private sealed class AutomaticHistoryBrowser : RecordingSurface, IRepositoryMemoryListSurface
    {
        public AutomaticHistoryBrowser()
            : base(["/memory", "/quit"])
        {
        }

        public Task ShowRepositoryMemoriesAsync(RepositoryMemoryListSnapshot snapshot, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The retained browser must expose its management callbacks.");

        public async Task ManageRepositoryMemoriesAsync(
            RepositoryMemoryListSnapshot snapshot,
            Func<RepositoryMemoryListItem, string?, CancellationToken, Task<RepositoryMemoryListSnapshot>> change,
            Func<RepositoryMemoryType, RepositoryMemoryOwnership, string, CancellationToken, Task<RepositoryMemoryListSnapshot>> add,
            Func<CancellationToken, Task<RepositoryMemoryListSnapshot>>? clearAutomaticHistory,
            Func<AutomaticHistoryCursor, CancellationToken, Task<AutomaticMemoryHistorySnapshot>>? loadHistoryPage,
            Func<AutomaticTurnSummary, string?, AutomaticHistoryCursor?, CancellationToken, Task<AutomaticMemoryHistorySnapshot>>? changeAutomaticSummary,
            CancellationToken cancellationToken = default)
        {
            // Open an older page and save a correction to its selected summary.
            var load = Assert.IsType<Func<AutomaticHistoryCursor, CancellationToken, Task<AutomaticMemoryHistorySnapshot>>>(loadHistoryPage);
            var changeSummary = Assert.IsType<Func<AutomaticTurnSummary, string?, AutomaticHistoryCursor?, CancellationToken, Task<AutomaticMemoryHistorySnapshot>>>(changeAutomaticSummary);
            var cursor = new AutomaticHistoryCursor(false, DateTimeOffset.UnixEpoch.AddDays(1), "boundary");
            var page = await load(cursor, cancellationToken);
            var original = Assert.Single(page.Entries);
            var corrected = await changeSummary(original, "Corrected conclusion", page.Cursor, cancellationToken);
            var entry = Assert.Single(corrected.Entries);
            Assert.Equal(cursor, corrected.Cursor);
            Assert.Equal(original with { Summary = "Corrected conclusion", Revision = 2 }, entry);

            // Use the observed revision to forget that item and refresh just its history page.
            var empty = await changeSummary(entry, null, corrected.Cursor, cancellationToken);
            Assert.Equal(cursor, empty.Cursor);
            Assert.Empty(empty.Entries);
        }
    }

    private sealed class AutomaticHistoryOperations : IAutomaticMemoryHistoryOperations
    {
        private AutomaticTurnSummary? _entry;
        private bool _forgotten;

        internal int Reads { get; private set; }

        internal int Changes { get; private set; }

        internal int Clears { get; private set; }

        internal string? RepositoryIdentity { get; private set; }

        public Task<AutomaticMemoryHistorySnapshot> LoadAsync(string repositoryIdentity, AutomaticHistoryCursor? cursor, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RepositoryIdentity = repositoryIdentity;
            Reads++;
            var entry = _entry ??= new(repositoryIdentity, "session", "turn", DateTimeOffset.UnixEpoch, "model", "v1", ManagedRepositoryMemoryKind.Decision, "Stored conclusion", [])
            {
                Id = RepositoryMemoryId.New(),
                Revision = 1,
            };
            return Task.FromResult(new AutomaticMemoryHistorySnapshot(false, _forgotten ? [] : [entry]) { Cursor = cursor });
        }

        public Task ChangeAsync(string repositoryIdentity, AutomaticTurnSummary entry, string? replacement, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(RepositoryIdentity, repositoryIdentity);
            Assert.Equal(_entry, entry);
            Changes++;
            if (replacement is null)
            {
                _forgotten = true;
            }
            else
            {
                _entry = entry with { Summary = replacement, Revision = entry.Revision + 1 };
            }

            return Task.CompletedTask;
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
