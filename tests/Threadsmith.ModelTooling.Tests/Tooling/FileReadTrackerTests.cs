namespace Threadsmith.ModelTooling.Tests.Tooling;

using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

public static class FileReadTrackerTests
{
    [Fact]
    public static async Task DelayedWriteReceiptPreservesNewerObservationAndOtherRunsAsync()
    {
        // Arrange: one run publishes a write, then sees a newer external edit before its receipt is delivered.
        var ct = TestContext.Current.CancellationToken;
        await using var scope = new ToolOperationScope(ct);
        var root = TestTemporaryPath.PhysicalPath();
        var tracker = Assert.IsType<FileReadTracker>(FileReadTracker.For(new ToolInvocationContext
        {
            RepositoryPath = root,
            OperationScope = scope,
            RequestedBy = "test",
        }));
        var path = Path.Combine(root, "notes.md");
        var writer = RunId.New();
        var other = RunId.New();
        tracker.RecordObserved(writer, path, "before");
        tracker.RecordObserved(other, path, "before");
        var snapshot = tracker.GetObservations(writer);
        tracker.RecordObserved(writer, path, "external");

        // Act: late or replayed completion must not replace the newer read, including for a deleted endpoint.
        tracker.RecordWritten(writer, path, "before", "authored");
        tracker.RecordWritten(writer, path, "before", null);

        // Assert: snapshots remain independent and observations remain separated by run.
        Assert.Equal("external", tracker.GetObserved(writer, path));
        Assert.Equal("before", tracker.GetObserved(other, path));
        Assert.Equal("before", snapshot[path]);
    }

    [Fact]
    public static async Task OwnWriteRecordsAuthoredIdentityRatherThanInterveningDiskStateAsync()
    {
        // Arrange: an unread file may be edited and the receipt identifies exactly what was authored.
        var ct = TestContext.Current.CancellationToken;
        await using var scope = new ToolOperationScope(ct);
        var root = TestTemporaryPath.PhysicalPath();
        var tracker = Assert.IsType<FileReadTracker>(FileReadTracker.For(new ToolInvocationContext
        {
            RepositoryPath = root,
            OperationScope = scope,
            RequestedBy = "test",
        }));
        var run = RunId.New();
        var path = Path.Combine(root, "notes.md");

        // Act: the write records its receipt identity without refreshing from potentially changed disk bytes.
        tracker.RecordWritten(run, path, "before", "authored");
        tracker.RecordWritten(run, path, "authored", "follow-up");
        tracker.RecordWritten(run, path, "before", "authored");

        // Assert: a delayed receipt cannot roll the observation back after a subsequent own write.
        Assert.Equal("follow-up", tracker.GetObserved(run, path));
    }
}
