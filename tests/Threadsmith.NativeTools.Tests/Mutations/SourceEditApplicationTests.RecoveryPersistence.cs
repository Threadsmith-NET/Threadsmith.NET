namespace Threadsmith.NativeTools.Tests.Mutations;

using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Threadsmith.Core;
using Threadsmith.Persistence;
using Xunit;

public sealed partial class SourceEditApplicationTests
{
    /// <summary>Ordinary reads and paged admission use metadata without deserializing retained bytes.</summary>
    [Fact]
    public async Task MetadataHistoryAndPagedRecoveryDoNotLoadCreationPayloads()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var bytes = Encoding.UTF8.GetBytes(new string('x', 128 * 1024));
        var record = await SeedPartialCreationAsync(fixture, fixture.Replace("Example", "Changed", false), bytes, ct);
        for (var index = 1; index < 65; index++)
        {
            Assert.True(await fixture.Store.TryBeginEffectAsync(record with { EffectId = Guid.NewGuid() }, ct));
        }

        await fixture.ReopenAsync(ct);
        var count = 0;
        await foreach (var metadata in fixture.Store.ReadUnresolvedEffectsAsync(record.RepositoryIdentity, ct))
        {
            Assert.Null(metadata.CreationContent);
            Assert.True(metadata.HasCreationContent);

            // Updating while enumeration is suspended proves readers were released before yield.
            await fixture.Store.CompleteEffectAsync(
                metadata.EffectId,
                new(metadata.EffectId, metadata.MutationSetId, SourceEditStatus.NotApplied, [], "metadata test"),
                ct);
            count++;
        }

        Assert.Equal(65, count);

        // A separate writer must commit while history enumeration is suspended, even in rollback-journal mode.
        await using var writer = new SqliteConnection(fixture.ConnectionString);
        await writer.OpenAsync(ct);
        Assert.Equal(0, SQLitePCL.raw.sqlite3_exec(writer.Handle, "CREATE TABLE history_writer_probe(sequence INTEGER PRIMARY KEY);"));

        // Measure completed-effect history separately from unresolved-effect enumeration.
        count = 0;
        var allocatedBeforeHistory = GC.GetTotalAllocatedBytes(precise: true);
        await foreach (var metadata in fixture.Store.ReadRunEffectsAsync(fixture.SessionId, fixture.RunId, ct))
        {
            Assert.Null(metadata.CreationContent);
            Assert.NotNull(metadata.Receipt);

            // Use SQLite directly so a retained reader fails immediately instead of waiting for managed busy retries.
            Assert.Equal(0, SQLitePCL.raw.sqlite3_exec(writer.Handle, "INSERT INTO history_writer_probe DEFAULT VALUES;"));
            count++;
        }

        var allocatedHistory = GC.GetTotalAllocatedBytes(precise: true) - allocatedBeforeHistory;
        Assert.Equal(65, count);
        Assert.Null((await fixture.Store.GetEffectAsync(record.EffectId, ct))!.CreationContent);
        Assert.Equal(bytes, Assert.Single((await fixture.Store.GetCreationContentAsync(record.EffectId, ct))!).Bytes);

        // Compare stored metadata and payload sizes independently of history-read allocations.
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SUM(length(CAST(intent_json AS BLOB))), (SELECT SUM(length(CAST(content_json AS BLOB))) FROM mutation_creation_content) FROM mutation_effects;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        var metadataBytes = reader.GetInt64(0);
        var payloadBytes = reader.GetInt64(1);
        Assert.True(metadataBytes < 65 * 2048);
        Assert.True(payloadBytes > 65 * bytes.LongLength);
        TestContext.Current.TestOutputHelper?.WriteLine($"65 effects: selected metadata JSON {metadataBytes} bytes; excluded payload JSON {payloadBytes} bytes; process-wide allocations during history read {allocatedHistory} bytes (includes concurrent activity, not a benchmark).");
    }

    /// <summary>Existing inline bytes move losslessly and duplicate intents cannot replace them.</summary>
    [Fact]
    public async Task InlineCreationEvidenceMigratesExactlyAndMigrationIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        byte[] bytes = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("exact\r\n")];
        var record = await SeedPartialCreationAsync(fixture, fixture.Replace("Example", "Changed", false), bytes, ct);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE mutation_creation_content; UPDATE mutation_effects SET intent_json = $inline;";
            command.Parameters.AddWithValue("$inline", JsonSerializer.Serialize(record));
            await command.ExecuteNonQueryAsync(ct);
            var migration = new MutationCreationContentMigration();
            await migration.ApplyAsync(connection, ct);
            await migration.ApplyAsync(connection, ct);
        }

        await fixture.ReopenAsync(ct);
        var metadata = (await fixture.Store.GetEffectAsync(record.EffectId, ct))!;
        Assert.True(metadata.HasCreationContent);
        Assert.Null(metadata.CreationContent);
        Assert.Equal(bytes, Assert.Single((await fixture.Store.GetCreationContentAsync(record.EffectId, ct))!).Bytes);
        Assert.False(await fixture.Store.TryBeginEffectAsync(record with { CreationContent = [] }, ct));
        Assert.Equal(bytes, Assert.Single((await fixture.Store.GetCreationContentAsync(record.EffectId, ct))!).Bytes);
    }

    /// <summary>Unavailable declared payloads fail closed without disrupting metadata history.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrCorruptLazyPayloadDoesNotAffectMetadataButBlocksRecovery(bool corrupt)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        var command = fixture.Replace("Example", "Changed", false);
        var record = await SeedPartialCreationAsync(fixture, command, Encoding.UTF8.GetBytes("exact"), ct);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var update = connection.CreateCommand();
            update.CommandText = corrupt ? "UPDATE mutation_creation_content SET content_json = 'invalid';" : "DELETE FROM mutation_creation_content;";
            await update.ExecuteNonQueryAsync(ct);
        }

        await fixture.ReopenAsync(ct);
        Assert.True((await fixture.Store.GetEffectAsync(record.EffectId, ct))!.HasCreationContent);
        Assert.Single(await fixture.Store.GetUnresolvedEffectsAsync(record.RepositoryIdentity, ct));
        Assert.Equal(SourceEditStatus.RecoveryRequired, (await fixture.Application.HandleAsync(command, ct)).Status);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Recovered.cs")));
    }

    /// <summary>Metadata and bytes commit atomically before the source writer is admitted.</summary>
    [Fact]
    public async Task PayloadInsertionFailureRollsBackMetadataBeforeWriterAdmission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await EditFixture.CreateAsync(ct);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var trigger = connection.CreateCommand();
            trigger.CommandText = "CREATE TRIGGER fail_creation BEFORE INSERT ON mutation_creation_content BEGIN SELECT RAISE(ABORT, 'payload persistence failed'); END;";
            await trigger.ExecuteNonQueryAsync(ct);
        }

        var command = fixture.Replace("unused", "unused", false);
        command = command with
        {
            Instructions = command.Instructions with
            {
                Mutations = [new CreateFileMutationProposal { RelativePath = "Never.cs", Content = new() { Text = "never" } }],
            },
        };
        await Assert.ThrowsAsync<SqliteException>(() => fixture.Application.HandleAsync(command, ct));
        Assert.Null(await fixture.Store.GetEffectAsync(command.EffectId, ct));
        Assert.Equal(0, fixture.Commits.Count);
        Assert.False(File.Exists(Path.Combine(fixture.Repository, "Never.cs")));
    }
}
