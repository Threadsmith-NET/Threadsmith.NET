namespace Threadsmith.Persistence;

using Microsoft.Data.Sqlite;

/// <summary>Preserves unfinished goals independently of lifecycle checkpoints.</summary>
public sealed class SessionGoalMigration : IDatabaseMigration
{
    /// <inheritdoc />
    public int Version => 24;

    /// <inheritdoc />
    public string Name => "Durable session goals";

    /// <inheritdoc />
    public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE session_catalog ADD COLUMN goal_text TEXT NULL;
            ALTER TABLE session_catalog ADD COLUMN goal_revision INTEGER NOT NULL DEFAULT 0;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
