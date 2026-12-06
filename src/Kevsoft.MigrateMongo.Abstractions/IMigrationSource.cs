namespace Kevsoft.MigrateMongo;

/// <summary>
/// Loads migrations and collection definitions. C# migrations are provided by a compile-time generated source; other
/// formats (e.g. scripts) can plug in by implementing this interface.
/// </summary>
public interface IMigrationSource
{
    /// <summary>
    /// Loads the migrations and collection definitions this source provides. It's called once per run, before anything
    /// connects to the database. A source that reads files or runs code to find its migrations (the migrate-mongo tool's
    /// JavaScript source runs each script's top-level code) does that work here, so it can be cancelled.
    /// </summary>
    /// <exception cref="MigrationSourceException">The source can't load; the message says why, for the user.</exception>
    ValueTask<MigrationSourceContents> LoadAsync(CancellationToken cancellationToken);
}

/// <summary>What an <see cref="IMigrationSource"/> provides.</summary>
/// <param name="Migrations">The migrations, in any order: the engine orders them by id.</param>
/// <param name="Collections">The collection and view definitions.</param>
public sealed record MigrationSourceContents(
    IReadOnlyList<MigrationDescriptor> Migrations,
    IReadOnlyList<CollectionDescriptor> Collections)
{
    /// <summary>No migrations and no collection definitions.</summary>
    public static MigrationSourceContents Empty { get; } = new([], []);
}
