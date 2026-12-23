namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;

/// <summary>Stores append-only turn history independently of curated memories and sessions.</summary>
public sealed class AutomaticMemorySchemaMigration : IDatabaseMigration
{
    /// <inheritdoc />
    public int Version => 25;

    /// <inheritdoc />
    public string Name => "Automatic turn memory history and search indexes";

    /// <inheritdoc />
    public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // Keep the content layout compatible with the shared vector and lexical storage helpers.
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE automatic_memory_repositories (
                repository_identity TEXT PRIMARY KEY, revision INTEGER NOT NULL,
                cleared_through_utc_ticks INTEGER NULL);
            CREATE TABLE automatic_memories (
                memory_id TEXT NOT NULL UNIQUE, repository_identity TEXT NOT NULL, text TEXT NOT NULL,
                content_hash TEXT NOT NULL, content_revision INTEGER NOT NULL CHECK(content_revision = 1),
                origin TEXT NOT NULL CHECK(origin = 'model'), sensitivity INTEGER NOT NULL,
                created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
                source_session_id TEXT NULL, source_run_id TEXT NULL, source_invocation_id TEXT NULL,
                inclusion_count INTEGER NOT NULL DEFAULT 0, last_included_at TEXT NULL,
                embedding BLOB NULL, embedding_space_id TEXT NULL, embedding_dimensions INTEGER NOT NULL DEFAULT 0,
                embedding_content_hash TEXT NULL, embedding_revision INTEGER NULL,
                memory_type INTEGER NOT NULL DEFAULT 0 CHECK(memory_type = 0),
                kind INTEGER NOT NULL DEFAULT 0 CHECK(kind BETWEEN 0 AND 5),
                ownership INTEGER NOT NULL DEFAULT 0 CHECK(ownership = 0),
                UNIQUE(repository_identity, memory_id));
            CREATE INDEX ix_automatic_memories_completed ON automatic_memories(repository_identity, created_at DESC, memory_id DESC);
            CREATE TABLE automatic_turn_provenance (
                repository_identity TEXT NOT NULL, memory_id TEXT NOT NULL, turn_id TEXT NOT NULL,
                model_profile_id TEXT NOT NULL, prompt_version TEXT NOT NULL,
                PRIMARY KEY(repository_identity, turn_id),
                UNIQUE(repository_identity, memory_id),
                FOREIGN KEY(repository_identity, memory_id) REFERENCES automatic_memories(repository_identity, memory_id) ON DELETE CASCADE);
            CREATE TABLE automatic_memory_concepts (
                repository_identity TEXT NOT NULL, memory_id TEXT NOT NULL, concept TEXT NOT NULL,
                PRIMARY KEY(repository_identity, memory_id, concept),
                FOREIGN KEY(repository_identity, memory_id) REFERENCES automatic_memories(repository_identity, memory_id) ON DELETE CASCADE);
            CREATE INDEX ix_automatic_memory_concept_lookup ON automatic_memory_concepts(repository_identity, concept, memory_id);
            CREATE VIRTUAL TABLE automatic_memories_fts USING fts5(text, content='automatic_memories', content_rowid='rowid', tokenize='unicode61');
            CREATE TRIGGER automatic_memories_insert AFTER INSERT ON automatic_memories BEGIN
                INSERT INTO automatic_memories_fts(rowid, text) VALUES(new.rowid, new.text);
            END;
            CREATE TRIGGER automatic_memories_delete AFTER DELETE ON automatic_memories BEGIN
                INSERT INTO automatic_memories_fts(automatic_memories_fts, rowid, text) VALUES('delete', old.rowid, old.text);
            END;
            CREATE TRIGGER automatic_memories_immutable BEFORE UPDATE OF text, content_hash, content_revision,
                origin, sensitivity, created_at, updated_at, source_session_id, source_run_id, source_invocation_id,
                memory_type, kind, ownership ON automatic_memories BEGIN
                SELECT RAISE(ABORT, 'Automatic summary content is immutable');
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
