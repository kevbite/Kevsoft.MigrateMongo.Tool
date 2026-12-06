using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The open cursors a script holds, by the number the runtime knows each one by. Whatever is still open when the engine
/// goes away is closed with it.
/// </summary>
internal sealed class CursorTable : IDisposable
{
    private readonly Dictionary<int, IAsyncCursor<BsonDocument>> _cursors = [];
    private int _next;

    public int Add(IAsyncCursor<BsonDocument> cursor)
    {
        var handle = ++_next;
        _cursors[handle] = cursor;
        return handle;
    }

    public bool TryGet(int handle, out IAsyncCursor<BsonDocument> cursor) => _cursors.TryGetValue(handle, out cursor!);

    public void Close(int handle)
    {
        if (_cursors.Remove(handle, out var cursor))
        {
            cursor.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var cursor in _cursors.Values)
        {
            cursor.Dispose();
        }

        _cursors.Clear();
    }
}
