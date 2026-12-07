using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.MongoDriver;

/// <summary>
/// Carries out an <see cref="IndexPlan"/> through <c>context.Track(...)</c>, so every index operation is recorded (and a
/// dropped index's full definition with it).
/// </summary>
internal static class IndexApplier
{
    public static async Task ApplyAsync(MigrationContext context, string collectionName, IndexPlan plan, CancellationToken cancellationToken)
    {
        var collection = context.Track(context.Database.GetCollection<BsonDocument>(collectionName));
        var database = context.Track(context.Database);
        foreach (var change in plan.Changes)
        {
            // A switch expression rather than a statement, so a kind of change that isn't handled here doesn't compile.
            var apply = change switch
            {
                PlannedChange.Create create => collection.CreateIndexAsync(create.Spec, cancellationToken),
                PlannedChange.Modify modify => ModifyAsync(database, collectionName, modify, cancellationToken),
                PlannedChange.Hide hide => CollModAsync(database, collectionName, new BsonDocument { { "name", hide.Name }, { "hidden", true } }, cancellationToken),
                PlannedChange.Rebuild rebuild => RebuildAsync(collection, collectionName, rebuild, cancellationToken),
                PlannedChange.Drop drop => collection.DropIndexAsync(drop.Name, cancellationToken: cancellationToken),
                PlannedChange.Keep => Task.CompletedTask,
            };
            await apply.ConfigureAwait(false);
        }
    }

    private static async Task ModifyAsync(TrackedDatabase database, string collection, PlannedChange.Modify change, CancellationToken cancellationToken)
    {
        foreach (var collMod in change.CollMods)
        {
            await CollModAsync(database, collection, collMod, cancellationToken).ConfigureAwait(false);
        }

        if (change.ConvertToUnique)
        {
            await ConvertToUniqueAsync(database, collection, change.Info.Index, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task<BsonDocument> CollModAsync(TrackedDatabase database, string collection, BsonDocument index, CancellationToken cancellationToken) =>
        database.RunCommandAsync(new BsonDocument { { "collMod", collection }, { "index", index } }, cancellationToken: cancellationToken);

    /// <summary>
    /// <c>prepareUnique</c> first (new duplicates are rejected), then <c>unique</c>, which fails if duplicates already exist.
    /// On failure, including cancellation, the index is left as it was.
    /// </summary>
    private static async Task ConvertToUniqueAsync(TrackedDatabase database, string collection, string index, CancellationToken cancellationToken)
    {
        var prepared = false;
        try
        {
            await CollModAsync(database, collection, new BsonDocument { { "name", index }, { "prepareUnique", true } }, cancellationToken).ConfigureAwait(false);
            prepared = true;
            await CollModAsync(database, collection, new BsonDocument { { "name", index }, { "unique", true } }, cancellationToken).ConfigureAwait(false);
        }
        // A prepareUnique the server rejected changed nothing; one that was cancelled or lost may still have been applied.
        catch (Exception e) when (prepared || e is not MongoCommandException)
        {
            try
            {
                await CollModAsync(database, collection, new BsonDocument { { "name", index }, { "prepareUnique", false } }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception revertError) when (revertError is MongoException or TimeoutException)
            {
                throw new InvalidOperationException(
                    $"Making {collection}.{index} unique failed ({e.Message}), and turning prepareUnique off again failed too ({revertError.Message}).", e);
            }

            throw;
        }
    }

    /// <summary>
    /// Drops the index and creates the declared one. If creating fails or is cancelled, the dropped index is created again.
    /// </summary>
    private static async Task RebuildAsync(
        TrackedCollection<BsonDocument> collection,
        string collectionName,
        PlannedChange.Rebuild change,
        CancellationToken cancellationToken)
    {
        // The drop itself isn't cancellable, so once it's sent the index is known to be gone and is restored on any failure.
        cancellationToken.ThrowIfCancellationRequested();
        await collection.DropIndexAsync(change.DropName, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        try
        {
            await collection.CreateIndexAsync(change.Spec, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            try
            {
                var restore = new BsonDocument(change.Existing.Where(element => element.Name is not ("v" or "ns")));
                await collection.CreateIndexAsync(restore, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restoreError) when (restoreError is MongoException or TimeoutException)
            {
                throw new InvalidOperationException(
                    $"Rebuilding {collectionName}.{change.DropName} failed ({e.Message}), and restoring the previous index failed too ({restoreError.Message}).", e);
            }

            throw new InvalidOperationException($"Rebuilding {collectionName}.{change.DropName} failed ({e.Message}); the previous index was restored.", e);
        }
    }

}
