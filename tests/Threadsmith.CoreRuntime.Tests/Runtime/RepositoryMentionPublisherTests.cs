namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

/// <summary>Exercises publication ordering using fixed versions and no repository or compiler.</summary>
public static class RepositoryMentionPublisherTests
{
    private static readonly Guid _engine = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly MentionVersion _initial = new(new(_engine), new(_engine), _engine, 1, "repo", default);

    /// <summary>File publication is independent of compilation but requires current repository authority.</summary>
    [Fact]
    public static async Task FilesDoNotRequireSemanticCoverageAndDisappearWhenOwnershipChanges()
    {
        // Arrange a files-only workspace and record actual semantic requests.
        var current = _initial;
        var projections = 0;
        var publisher = new RepositoryMentionPublisher(
            () => current,
            (version, _) => [version.Root + ".cs"],
            (_, _, _) =>
            {
                projections++;
                return Task.FromResult(ImmutableArray<MentionType>.Empty);
            },
            NullLogger.Instance);
        var token = TestContext.Current.CancellationToken;

        // Act and assert that file completion is independent of compilation.
        await publisher.RefreshAsync(token);
        var catalog = Assert.IsType<RepositoryMentionCatalog>(publisher.Read());
        Assert.Equal("repo.cs", Assert.Single(catalog.Files));
        Assert.Empty(catalog.Types);
        await publisher.RefreshAsync(token);
        Assert.Same(catalog, publisher.Read());
        Assert.Equal(0, projections);

        // Rebinding invalidates the old selection immediately, even before the next projection.
        current = current with { Session = new(Guid.Empty) };
        Assert.Null(publisher.Read());
        current = _initial with { PolicyGeneration = 2 };
        Assert.Null(publisher.Read());
        current = _initial with { Workspace = new(Guid.Empty), Root = "other" };
        Assert.Null(publisher.Read());
        await publisher.RefreshAsync(token);
        Assert.Equal("other.cs", Assert.Single(publisher.Read()!.Files));
    }

    /// <summary>Reconciliation detects a rename without invalidating unchanged snapshots.</summary>
    [Fact]
    public static async Task ReconciliationReplacesOnlyChangedFileInventories()
    {
        // Arrange a files-only repository without any semantic generation change.
        var path = ".inbox/settings.json";
        var publisher = new RepositoryMentionPublisher(
            () => _initial,
            (_, _) => [path],
            (_, _, _) => throw new InvalidOperationException(),
            NullLogger.Instance);
        var token = TestContext.Current.CancellationToken;
        var notifications = 0;

        // Simulate the inventory checks directly, without a timer or filesystem.
        await publisher.RefreshAsync(true, () => notifications++, token);
        var original = publisher.Read();
        await publisher.RefreshAsync(true, () => notifications++, token);
        Assert.Same(original, publisher.Read());
        path = ".inbox/renamed.json";
        await publisher.RefreshAsync(true, () => notifications++, token);

        // Only actual membership changes should invalidate a selected row.
        Assert.Equal(2, notifications);
        Assert.NotSame(original, publisher.Read());
        Assert.Equal(path, Assert.Single(publisher.Read()!.Files));
    }

    /// <summary>Only source and the root inbox are offered, even before compiler coverage.</summary>
    [Fact]
    public static async Task InventoryExcludesArtifactsButKeepsTestSourceAndAllInboxFormats()
    {
        // Apply the production descent predicate before considering files in a directory.
        string[] directories =
        [
            "src", "tests", "tests/TestResults", "artifacts", "obj", "bin", ".threadsmith", "node_modules", "src/.inbox",
            ".inbox", ".inbox/artifacts", ".inbox/bin", ".inbox/obj", ".inbox/.git",
        ];
        Assert.Equal(
            ["src", "tests", ".inbox", ".inbox/artifacts", ".inbox/bin", ".inbox/obj"],
            directories.Where(path => ListFilesTool.IncludeMentionPath(path, directory: true)));

        // Only eligible files would reach read authorization, including nested inbox outputs.
        string[] files =
        [
            "src/App.cs", "tests/AppTests.CS", "tests/TestResults/Stub.cs", "artifacts/Generated.cs",
            "obj/Build.cs", "bin/Copy.cs", ".threadsmith/cache/Temp.cs", "README.md", "App.cs.bak", "config.json",
            ".inbox/report.md", ".inbox/artifacts/result.json", ".inbox/bin/report.md", ".inbox/obj/data.json", ".inbox/nested/data",
            ".inbox/.git/config", ".inbox-old/info.md", "src/.inbox/notes.txt",
        ];
        var publisher = new RepositoryMentionPublisher(
            () => _initial,
            (_, _) => files.Where(path => ListFilesTool.IncludeMentionPath(path, directory: false)),
            (_, _, _) => throw new InvalidOperationException(),
            NullLogger.Instance);

        // Publish without a filesystem or semantic engine.
        await publisher.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(
            ["src/App.cs", "tests/AppTests.CS", ".inbox/report.md", ".inbox/artifacts/result.json", ".inbox/bin/report.md", ".inbox/obj/data.json", ".inbox/nested/data"],
            publisher.Read()!.Files);
        Assert.Equal(MentionCatalogStatus.UpToDate, publisher.Status);
    }

    /// <summary>Distinguishes active coverage updates from failures and subsequent recovery.</summary>
    [Fact]
    public static async Task RefreshActivityEndsEvenWhenProjectionFails()
    {
        // Publish a files-only snapshot before semantic coverage becomes available.
        var current = _initial;
        var projection = new TaskCompletionSource<ImmutableArray<MentionType>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new RepositoryMentionPublisher(
            () => current,
            (_, _) => ["App.cs"],
            (_, _, cancellation) => projection.Task.WaitAsync(cancellation),
            NullLogger.Instance);
        var cancellation = TestContext.Current.CancellationToken;
        await publisher.RefreshAsync(cancellation);

        // Hold the projection open to check the status independently of timer cadence.
        current = current with { Semantic = (_engine, 1, 1) };
        var pending = publisher.RefreshAsync(cancellation);
        Assert.Equal(MentionCatalogStatus.Refreshing, publisher.Status);
        projection.SetException(new InvalidOperationException());
        await pending;
        Assert.Equal(MentionCatalogStatus.Degraded, publisher.Status);

        // A subsequent successful reconciliation clears the degraded indicator.
        projection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        projection.SetResult([]);
        await publisher.RefreshAsync(true, null, cancellation);
        Assert.Equal(MentionCatalogStatus.UpToDate, publisher.Status);
    }

    /// <summary>Delayed results cannot replace a newer semantic generation.</summary>
    [Fact]
    public static async Task OlderProjectionCannotReplaceNewerCoverage()
    {
        // Arrange a slow first projection with a synchronously available inventory.
        var current = _initial with { Semantic = (_engine, 1, 1) };
        var late = new TaskCompletionSource<ImmutableArray<MentionType>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var token = TestContext.Current.CancellationToken;
        var publisher = new RepositoryMentionPublisher(
            () => current,
            (_, _) =>
            {
                scans++;
                return ["Payment.cs"];
            },
            (version, _, cancellation) => version.Semantic.Generation == 1
                ? late.Task.WaitAsync(cancellation)
                : Task.FromResult<ImmutableArray<MentionType>>([new("New", "Billing.New", "Payment.cs", "Billing", [])]),
            NullLogger.Instance);

        // Deliver a newer generation first, leaving files usable during projection.
        var pending = publisher.RefreshAsync(token);
        Assert.Equal(MentionCatalogStatus.Building, publisher.Status);
        Assert.Equal("Payment.cs", Assert.Single(publisher.Read()!.Files));
        current = current with { Semantic = (_engine, 1, 2) };
        await publisher.RefreshAsync(token);
        var newer = Assert.IsType<RepositoryMentionCatalog>(publisher.Read());
        late.SetResult([new("Old", "Billing.Old", "Payment.cs", "Billing", [])]);
        await pending;

        // The delayed result cannot displace the newer publication or trigger another scan.
        Assert.Same(newer, publisher.Read());
        Assert.Equal(MentionCatalogStatus.UpToDate, publisher.Status);
        Assert.Equal("Billing.New", Assert.Single(newer.Types).QualifiedName);
        Assert.Equal(1, scans);
    }
}
