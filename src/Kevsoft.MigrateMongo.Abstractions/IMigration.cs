namespace Kevsoft.MigrateMongo;

/// <summary>
/// A single MongoDB migration. Implementations must be decorated with <see cref="MigrationAttribute"/>.
/// </summary>
public interface IMigration
{
    /// <summary>Applies the migration.</summary>
    Task UpAsync(MigrationContext context, CancellationToken cancellationToken);

    /// <summary>Reverts what <see cref="UpAsync"/> did, for <c>down</c>.</summary>
    Task DownAsync(MigrationContext context, CancellationToken cancellationToken);
}
