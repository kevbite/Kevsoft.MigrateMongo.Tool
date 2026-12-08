using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.MongoDriver;

/// <summary>
/// Carries out a <see cref="SearchIndexPlan"/> through <c>context.Track(...)</c>, so every search index command is recorded
/// (and a dropped index's full definition with it). The collection exists by then: every managed collection is created
/// explicitly before its indexes. A type change (or a failed-build rebuild) drops then creates, waiting for the old index to disappear
/// in between so the name is free. When waiting is on, it polls <c>$listSearchIndexes</c> until each created or updated index
/// (and each already declared one still building) has reached <c>READY</c> with the requested definition, and until each
/// dropped index has gone.
/// </summary>
internal static class SearchIndexApplier
{
    public static async Task ApplyAsync(
        MigrationContext context,
        string collectionName,
        SearchIndexPlan plan,
        bool waitForReady,
        TimeSpan waitTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (plan.Changes.All(c => c is SearchPlannedChange.Keep) && (!waitForReady || plan.Pending.Count == 0))
        {
            return;
        }

        var database = context.Track(context.Database);
        var collection = context.Database.GetCollection<BsonDocument>(collectionName);

        foreach (var change in plan.Changes)
        {
            // A switch expression rather than a statement, so a kind of change that isn't handled here doesn't compile.
            var apply = change switch
            {
                SearchPlannedChange.Create create => RunAsync(create.Command, create.Name, create.Definition),
                SearchPlannedChange.Update update => RunAsync(update.Command, update.Name, update.Definition),
                SearchPlannedChange.Recreate recreate => RecreateAsync(recreate),
                // When waiting is on, a drop waits too, so the run doesn't return with the index still listed.
                SearchPlannedChange.Drop drop => DropAsync(drop.Command, drop.Name, drop.DroppedIndex, waitForGone: waitForReady),
                SearchPlannedChange.Keep => Task.CompletedTask,
            };
            await apply.ConfigureAwait(false);
        }

        if (waitForReady)
        {
            foreach (var name in plan.Pending)
            {
                await WaitForReadyAsync(collection, collectionName, name, null, waitTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        async Task RunAsync(BsonDocument command, string name, BsonDocument definition)
        {
            await database.RunCommandAsync(command, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (waitForReady)
            {
                await WaitForReadyAsync(collection, collectionName, name, definition, waitTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        async Task DropAsync(BsonDocument command, string name, BsonDocument droppedIndex, bool waitForGone)
        {
            var statement = new BsonDocument { { "command", command }, { "droppedIndex", droppedIndex } };
            await database.RunCommandAsync(command, recordStatement: statement, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (waitForGone)
            {
                await WaitForGoneAsync(collection, collectionName, name, waitTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        // The name is only free once the drop has finished, so it always waits for that before creating.
        async Task RecreateAsync(SearchPlannedChange.Recreate change)
        {
            await DropAsync(change.DropCommand, change.Name, change.DroppedIndex, waitForGone: true).ConfigureAwait(false);
            await RunAsync(change.CreateCommand, change.Name, change.Definition).ConfigureAwait(false);
        }
    }

    /// <summary>Polls until the named index is no longer listed.</summary>
    private static async Task WaitForGoneAsync(
        IMongoCollection<BsonDocument> collection,
        string collectionName,
        string name,
        TimeSpan waitTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        while (await LatestAsync(collection, name, cancellationToken).ConfigureAwait(false) is not null)
        {
            if (timeProvider.GetElapsedTime(started) >= waitTimeout)
            {
                throw new TimeoutException(
                    $"Search index {collectionName}.{name} wasn't dropped within {waitTimeout.TotalSeconds:0} seconds.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WaitForReadyAsync(
        IMongoCollection<BsonDocument> collection,
        string collectionName,
        string name,
        BsonDocument? expectedDefinition,
        TimeSpan waitTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        while (true)
        {
            var index = await LatestAsync(collection, name, cancellationToken).ConfigureAwait(false);
            var status = index?.GetValue("status", BsonNull.Value) is BsonString s ? s.AsString : null;

            // Check failure first: a FAILED build never becomes ready, so waiting out the timeout would only hide it.
            if (string.Equals(status, "FAILED", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Search index {collectionName}.{name} failed to build (status FAILED).");
            }

            // Only READY with the requested definition means the new definition is serving: during an online update the
            // previous definition stays queryable while the new one builds, so queryable alone would return too early.
            if (index is not null &&
                string.Equals(status, "READY", StringComparison.Ordinal) &&
                index.GetValue("queryable", false).ToBoolean() &&
                DefinitionReady(index, expectedDefinition))
            {
                return;
            }

            if (timeProvider.GetElapsedTime(started) >= waitTimeout)
            {
                throw new TimeoutException(
                    $"Search index {collectionName}.{name} wasn't ready within {waitTimeout.TotalSeconds:0} seconds (status {status ?? "unknown"}).");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool DefinitionReady(BsonDocument index, BsonDocument? expectedDefinition) =>
        expectedDefinition is null ||
        SearchIndexPlanner.SameDefinition(index.GetValue("latestDefinition", BsonNull.Value) as BsonDocument, expectedDefinition);

    private static async Task<BsonDocument?> LatestAsync(IMongoCollection<BsonDocument> collection, string name, CancellationToken cancellationToken)
    {
        using var cursor = await collection.SearchIndexes.ListAsync(name, null, cancellationToken).ConfigureAwait(false);
        var indexes = await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
        return indexes.FirstOrDefault(i => i.GetValue("name", "").AsString == name);
    }
}
