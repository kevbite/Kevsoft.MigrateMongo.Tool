using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.MongoDriver;

/// <summary>
/// Carries out a <see cref="CollectionOptionsPlan"/> through <c>context.Track(...)</c>, so every <c>create</c>,
/// <c>collMod</c> and <c>convertToCapped</c> is recorded, with the server's previous values alongside each change.
/// </summary>
internal static class CollectionOptionsApplier
{
    public static async Task ApplyAsync(MigrationContext context, CollectionOptionsPlan plan, CancellationToken cancellationToken)
    {
        var database = context.Track(context.Database);
        foreach (var change in plan.Changes)
        {
            // A switch expression rather than a statement, so a kind of change that isn't handled here doesn't compile.
            var apply = change switch
            {
                CollectionOptionsChange.CreateCollection create => RunAsync(database, [create.Command], null, cancellationToken),
                CollectionOptionsChange.CreateView create => RunAsync(database, [create.Command], null, cancellationToken),
                CollectionOptionsChange.ConvertToCapped convert => RunAsync(database, [convert.Command], convert.Previous, cancellationToken),
                CollectionOptionsChange.Modify modify => RunAsync(database, modify.Commands, modify.Previous, cancellationToken),
                // Recreating a view drops then creates, which can't be done in place and leaves nothing behind if it fails, so
                // it has its own recovery path rather than the straight run-each-command one.
                CollectionOptionsChange.RecreateView recreate => RecreateViewAsync(database, recreate, cancellationToken),
                CollectionOptionsChange.Report => Task.CompletedTask,
            };
            await apply.ConfigureAwait(false);
        }
    }

    /// <summary>Runs each command in order, recording the server's previous values alongside it when there are any.</summary>
    private static async Task RunAsync(TrackedDatabase database, IReadOnlyList<BsonDocument> commands, BsonDocument? previous, CancellationToken cancellationToken)
    {
        foreach (var command in commands)
        {
            var statement = previous is null ? null : new BsonDocument { { "command", command }, { "previous", previous } };
            await database.RunCommandAsync(command, recordStatement: statement, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drops the view and creates it with the declared definition (a view's collation can't be changed in place). The drop
    /// isn't cancellable, so once it's sent the view is known to be gone: if creating the new definition fails or is cancelled,
    /// the previous definition is created again with a non-cancelled token, so a working view is never left missing.
    /// </summary>
    private static async Task RecreateViewAsync(TrackedDatabase database, CollectionOptionsChange.RecreateView change, CancellationToken cancellationToken)
    {
        var name = change.View;
        var drop = new BsonDocument("drop", name);

        cancellationToken.ThrowIfCancellationRequested();
        var dropStatement = new BsonDocument { { "command", drop }, { "previous", change.Previous } };
        await database.RunCommandAsync(drop, recordStatement: dropStatement, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        try
        {
            await database.RunCommandAsync(change.Create, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            try
            {
                await database.RunCommandAsync(RestoreView(name, change.Previous), cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restoreError) when (restoreError is MongoException or TimeoutException)
            {
                throw new InvalidOperationException(
                    $"Recreating view {name} failed ({e.Message}), and restoring the previous view failed too ({restoreError.Message}).", e);
            }

            throw new InvalidOperationException($"Recreating view {name} failed ({e.Message}); the previous view was restored.", e);
        }
    }

    /// <summary>A <c>create</c> that rebuilds the view as it was, from the <c>viewOn</c>, pipeline and collation captured before the drop.</summary>
    private static BsonDocument RestoreView(string name, BsonDocument previous)
    {
        var create = new BsonDocument
        {
            { "create", name },
            { "viewOn", previous.GetValue("viewOn", "") },
            { "pipeline", previous.GetValue("pipeline", new BsonArray()) },
        };
        // The server reports a collation with an ICU version that create rejects, so restore every other field of it.
        if (previous.GetValue("collation", null) is BsonDocument collation)
        {
            create["collation"] = new BsonDocument(collation.Where(e => e.Name != "version"));
        }

        return create;
    }
}
