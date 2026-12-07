namespace Kevsoft.MigrateMongo;

/// <summary>Which way a run moves migrations.</summary>
public enum MigrationDirection
{
    /// <summary>Applying migrations (<c>up</c>).</summary>
    Up,
    /// <summary>Rolling migrations back (<c>down</c>).</summary>
    Down,
}

/// <summary>The run a migration is part of.</summary>
/// <param name="RunId">Identifies this run of the tool or runner; it is recorded with each migration it applies or rolls back.</param>
/// <param name="Batch">The batch number. Each <c>up</c> applies its pending migrations as one batch; a rollback carries the batch the migration was applied in.</param>
/// <param name="Direction">Whether the migration is being applied or rolled back.</param>
/// <param name="Transactional">Whether the migration is running inside a transaction.</param>
/// <param name="Environment">The configured environment name, if any.</param>
public sealed record MigrationRunInfo(
    string RunId,
    int Batch,
    MigrationDirection Direction,
    bool Transactional,
    string? Environment);
