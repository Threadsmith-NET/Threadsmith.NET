namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;

/// <summary>Allows corrections to retained automatic summaries without changing turn provenance.</summary>
public sealed class AutomaticMemoryEditingMigration : IDatabaseMigration
{
    /// <inheritdoc />
    public int Version => 26;

    /// <inheritdoc />
    public string Name => "Automatic turn memory corrections";

    /// <inheritdoc />
    public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // Every existing revision is 1. Replace the fixed column while keeping row IDs and dependent tables.
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TRIGGER automatic_memories_immutable;
            ALTER TABLE automatic_memories DROP COLUMN content_revision;
            ALTER TABLE automatic_memories ADD COLUMN content_revision INTEGER NOT NULL DEFAULT 1 CHECK(content_revision >= 1);
            CREATE TRIGGER automatic_memories_immutable BEFORE UPDATE OF
                origin, sensitivity, created_at, source_session_id, source_run_id, source_invocation_id,
                memory_type, kind, ownership ON automatic_memories BEGIN
                SELECT RAISE(ABORT, 'Automatic summary provenance is immutable');
            END;
            CREATE TRIGGER automatic_memories_update AFTER UPDATE OF text ON automatic_memories BEGIN
                INSERT INTO automatic_memories_fts(automatic_memories_fts, rowid, text) VALUES('delete', old.rowid, old.text);
                INSERT INTO automatic_memories_fts(rowid, text) VALUES(new.rowid, new.text);
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
