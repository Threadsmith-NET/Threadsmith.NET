namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;

/// <summary>Separates exact recovery bytes from ordinary mutation metadata reads.</summary>
public sealed class MutationCreationContentMigration : IDatabaseMigration
{
    /// <inheritdoc />
    public int Version => 22;

    /// <inheritdoc />
    public string Name => "Lazy mutation creation recovery content";

    /// <inheritdoc />
    public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS mutation_creation_content (
                effect_id TEXT PRIMARY KEY REFERENCES mutation_effects(effect_id) ON DELETE CASCADE,
                content_json TEXT NOT NULL
            );
            INSERT OR IGNORE INTO mutation_creation_content(effect_id, content_json)
            SELECT effect_id, json_extract(intent_json, '$.CreationContent') FROM mutation_effects
            WHERE json_type(intent_json, '$.CreationContent') = 'array';
            UPDATE mutation_effects SET intent_json = json_set(
                json_remove(intent_json, '$.CreationContent'), '$.HasCreationContent',
                json(CASE WHEN json_type(intent_json, '$.CreationContent') = 'array' THEN 'true' ELSE 'false' END))
            WHERE json_type(intent_json, '$.HasCreationContent') IS NULL
                OR json_type(intent_json, '$.CreationContent') = 'array';
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
