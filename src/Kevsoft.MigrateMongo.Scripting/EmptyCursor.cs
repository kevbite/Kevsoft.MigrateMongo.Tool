using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>The cursor of an aggregation that writes ($out or $merge) and so returns no documents.</summary>
internal sealed class EmptyCursor : IAsyncCursor<BsonDocument>
{
    public static readonly EmptyCursor Instance = new();

    public IEnumerable<BsonDocument> Current => [];

    public bool MoveNext(CancellationToken cancellationToken = default) => false;

    public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public void Dispose()
    {
    }
}
