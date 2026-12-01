namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;

/// <summary>Adds bounded evidence storage independently of receipt recovery grants.</summary>
public sealed class EvidenceArchiveMigration : IDatabaseMigration
{
    /// <summary>Shared startup and migration schema.</summary>
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS evidence_archive_stages (
            stage_id TEXT PRIMARY KEY, recorded_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS evidence_archive (
            stage_id TEXT NOT NULL, session_id TEXT NOT NULL, evidence_id TEXT NOT NULL,
            run_id TEXT, metadata TEXT NOT NULL, metadata_length INTEGER NOT NULL,
            content_hash TEXT, length INTEGER NOT NULL, total_lines INTEGER NOT NULL,
            is_decision INTEGER NOT NULL, relevance REAL NOT NULL, collected_at TEXT NOT NULL,
            recorded_at TEXT NOT NULL,
            PRIMARY KEY(stage_id, session_id, evidence_id));
        CREATE INDEX IF NOT EXISTS ix_evidence_archive_hash ON evidence_archive(content_hash);
        CREATE INDEX IF NOT EXISTS ix_evidence_archive_run ON evidence_archive(stage_id, session_id, run_id);
        CREATE INDEX IF NOT EXISTS ix_evidence_archive_parent ON evidence_archive(stage_id, session_id, is_decision DESC, relevance DESC, collected_at, evidence_id);
        CREATE INDEX IF NOT EXISTS ix_evidence_archive_child ON evidence_archive(stage_id, session_id, relevance DESC, evidence_id);
        CREATE INDEX IF NOT EXISTS ix_evidence_archive_age ON evidence_archive(stage_id, recorded_at, session_id, evidence_id);
        """;

    /// <inheritdoc />
    public int Version => 23;

    /// <inheritdoc />
    public string Name => "Bounded evidence archive storage";

    /// <inheritdoc />
    public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = SchemaSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
