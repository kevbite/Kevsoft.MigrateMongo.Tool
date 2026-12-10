using System.Text.RegularExpressions;
using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Protocol;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.MongoDriver;

/// <summary>
/// Stores migration state in <c>{name}</c>, history in <c>{name}.history</c>, the lock in <c>{name}.lock</c> and collection
/// definition state in <c>{name}.collections</c>. Documents are mapped by hand (no class maps) so nothing depends on driver
/// serialization conventions.
/// </summary>
public sealed class MongoMigrationStore : IMigrationStore
{
    private const string LockId = "lock";
    private const string FenceId = "fence";
    private const int DuplicateKeyCode = 11000;

    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<BsonDocument> _states;
    private readonly IMongoCollection<BsonDocument> _history;
    private readonly IMongoCollection<BsonDocument> _lock;
    private readonly IMongoCollection<BsonDocument> _collections;
    private bool _initialized;
    private bool? _supportsTransactions;

    /// <summary>Creates a store for the state collections in <paramref name="database"/>.</summary>
    /// <param name="database">
    /// The database the collections are in. Must not be null. Outside a transaction the store reads from and writes to its
    /// primary with majority read and write concerns, whatever the database is configured with.
    /// </param>
    /// <param name="stateCollection">
    /// The state collection's name, e.g. <c>_migrations</c>; the other collections are named after it, with <c>.history</c>,
    /// <c>.lock</c> and <c>.collections</c> added. Must not be null.
    /// </param>
    public MongoMigrationStore(IMongoDatabase database, string stateCollection)
    {
        // Always the primary with majority read and write concerns, whatever the connection string (or an application's
        // IMongoClient) says: a secondary can be missing the latest state or lock, and a write that only one node has
        // can be rolled back by a failover. Writes inside a transaction use the transaction's concerns instead.
        _database = database;
        database = database
            .WithReadPreference(ReadPreference.Primary)
            .WithReadConcern(ReadConcern.Majority)
            .WithWriteConcern(WriteConcern.WMajority);
        _states = database.GetCollection<BsonDocument>(stateCollection);
        _history = database.GetCollection<BsonDocument>(stateCollection + ".history");
        _lock = database.GetCollection<BsonDocument>(stateCollection + ".lock");
        _collections = database.GetCollection<BsonDocument>(stateCollection + ".collections");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredCollectionState>> GetCollectionStatesAsync(CancellationToken cancellationToken)
    {
        var documents = await _collections.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(ToCollectionState).ToList();
    }

    /// <inheritdoc />
    public Task SaveCollectionStateAsync(StoredCollectionState state, CancellationToken cancellationToken) =>
        _collections.ReplaceOneAsync(new BsonDocument("_id", state.Name), ToDocument(state), new ReplaceOptions { IsUpsert = true }, cancellationToken);

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        // Creating the indexes also creates the collections, so they exist before any transaction writes to them.
        await _states.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("batch", 1), new CreateIndexOptions { Name = "batch_1" }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _history.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument { { "migrationId", 1 }, { "at", -1 } }, new CreateIndexOptions { Name = "migrationId_1_at_-1" }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _lock.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument("expiresAt", 1), new CreateIndexOptions { Name = "expiresAt_1" }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredMigrationState>> GetStatesAsync(CancellationToken cancellationToken, bool includeOperations = false)
    {
        var find = _states.Find(FilterDefinition<BsonDocument>.Empty);
        var documents = includeOperations
            ? await find.ToListAsync(cancellationToken).ConfigureAwait(false)
            : await find.Project<BsonDocument>(new BsonDocument("operations", 0)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(ToState).ToList();
    }

    /// <inheritdoc />
    /// <exception cref="MongoWriteException">
    /// The state is <c>applying</c>, or written in a transaction, and the migration already has a state document.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="scope"/> is transactional but isn't a <see cref="MongoExecutionScope"/>.</exception>
    public Task SaveStateAsync(StoredMigrationState state, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        var filter = new BsonDocument("_id", state.Id);
        var document = ToDocument(state);
        if (scope?.Transactional == true)
        {
            var session = SessionOf(scope) ?? throw new InvalidOperationException("A transactional scope has no MongoDB session.");
            return _states.InsertOneAsync(session, document, options: null, cancellationToken);
        }

        if (state.State == MigrationStates.Applying)
        {
            return _states.InsertOneAsync(document, options: null, cancellationToken);
        }

        return _states.ReplaceOneAsync(filter, document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteStateAsync(string id, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        var filter = new BsonDocument("_id", id);
        return SessionOf(scope) is { } session
            ? _states.DeleteOneAsync(session, filter, options: null, cancellationToken)
            : _states.DeleteOneAsync(filter, cancellationToken);
    }

    /// <inheritdoc />
    public Task AppendHistoryAsync(HistoryRecord record, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        var document = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "migrationId", record.MigrationId },
            { "name", record.Name },
            { "event", record.Event },
            { "direction", record.Direction },
            { "runId", record.RunId },
            { "at", record.At },
        };
        AddIfNotNull(document, "kind", record.Kind);
        AddIfNotNull(document, "batch", record.Batch);
        AddIfNotNull(document, "durationMs", record.DurationMs);
        AddIfNotNull(document, "checksum", record.Checksum);
        AddIfNotNull(document, "error", record.Error);
        AddIfNotNull(document, "host", record.Host);
        MigrationOutputMapper.Write(document, record.Output);

        return SessionOf(scope) is { } session
            ? _history.InsertOneAsync(session, document, options: null, cancellationToken)
            : _history.InsertOneAsync(document, options: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HistoryRecord>> GetHistoryAsync(string? migrationId, int limit, CancellationToken cancellationToken)
    {
        var filter = migrationId is null ? new BsonDocument() : new BsonDocument("migrationId", migrationId);
        var documents = await _history.Find(filter)
            .Sort(new BsonDocument { { "at", -1 }, { "_id", -1 } })
            .Limit(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return documents.AsEnumerable().Reverse().Select(d => new HistoryRecord
        {
            MigrationId = d["migrationId"].AsString,
            Name = GetString(d, "name") ?? "",
            Kind = GetString(d, "kind"),
            Event = GetString(d, "event") ?? "",
            Direction = GetString(d, "direction") ?? "",
            RunId = GetString(d, "runId") ?? "",
            At = d["at"].ToUniversalTime(),
            Batch = d.TryGetValue("batch", out var batch) && batch.IsNumeric ? batch.ToInt32() : null,
            DurationMs = d.TryGetValue("durationMs", out var duration) && duration.IsNumeric ? duration.ToInt64() : null,
            Checksum = GetString(d, "checksum"),
            Error = GetString(d, "error"),
            Host = GetString(d, "host"),
            Output = MigrationOutputMapper.Read(d),
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetHistoryIdsAsync(string prefix, CancellationToken cancellationToken)
    {
        // An anchored prefix match can use the migrationId index.
        var filter = new BsonDocument("migrationId", new BsonRegularExpression("^" + Regex.Escape(prefix)));
        using var cursor = await _history.DistinctAsync<string>("migrationId", filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // The lock's times all come from the server's clock ($$NOW), so runs on machines whose clocks disagree still agree on
    // whether it has expired.

    /// <inheritdoc />
    public async Task<LockInfo?> TryAcquireLockAsync(string runId, string? host, TimeSpan ttl, CancellationToken cancellationToken)
    {
        try
        {
            if (await SupportsTransactionsAsync(cancellationToken).ConfigureAwait(false))
            {
                // Lease and fence ownership change in the same commit; heartbeats only update the lease.
                return await InLockTransactionAsync(
                    (session, ct) => TryAcquireLockCoreAsync(runId, host, ttl, session, ct), cancellationToken).ConfigureAwait(false);
            }

            return await TryAcquireLockCoreAsync(runId, host, ttl, null, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoCommandException e) when (e.Code == DuplicateKeyCode)
        {
            // Another run created the lock at the same moment and the server didn't retry the upsert; that run has it.
            return null;
        }
    }

    private async Task<LockInfo?> TryAcquireLockCoreAsync(
        string runId, string? host, TimeSpan ttl, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        // One atomic upsert: take the lock if there isn't one or it has expired (a missing expiresAt sorts before any
        // date), otherwise leave it as it is. The document it returns says who holds the lock.
        static BsonDocument IfTaken(BsonValue taken, string field) => new("$cond", new BsonArray { "$_take", taken, "$" + field });
        var update = Pipeline(
            new BsonDocument("$set", new BsonDocument("_take", Expired)),
            new BsonDocument("$set", new BsonDocument
            {
                { "runId", IfTaken(new BsonDocument("$literal", runId), "runId") },
                { "host", IfTaken(new BsonDocument("$literal", (BsonValue?)host ?? BsonNull.Value), "host") },
                { "acquiredAt", IfTaken("$$NOW", "acquiredAt") },
                { "expiresAt", IfTaken(ExpiresIn(ttl), "expiresAt") },
                { "heartbeatAt", IfTaken("$$NOW", "heartbeatAt") },
            }),
            new BsonDocument("$unset", "_take"));

        var filter = new BsonDocument("_id", LockId);
        var options = new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After };
        var document = session is null
            ? await _lock.FindOneAndUpdateAsync(filter, update, options, cancellationToken).ConfigureAwait(false)
            : await _lock.FindOneAndUpdateAsync(session, filter, update, options, cancellationToken).ConfigureAwait(false);
        if (session is not null && GetString(document, "runId") == runId)
        {
            await _lock.ReplaceOneAsync(session, new BsonDocument("_id", FenceId),
                new BsonDocument { { "_id", FenceId }, { "runId", runId } },
                new ReplaceOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
        }

        return GetString(document, "runId") == runId ? ToLock(document) : null;
    }

    /// <inheritdoc />
    public async Task<bool> RenewLockAsync(string runId, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var result = await _lock.UpdateOneAsync(
            new BsonDocument { { "_id", LockId }, { "runId", runId } },
            Pipeline(new BsonDocument("$set", new BsonDocument { { "expiresAt", ExpiresIn(ttl) }, { "heartbeatAt", "$$NOW" } })),
            options: null,
            cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc />
    public async Task ReleaseLockAsync(string runId, CancellationToken cancellationToken)
    {
        var filter = new BsonDocument { { "_id", LockId }, { "runId", runId } };
        if (!await SupportsTransactionsAsync(cancellationToken).ConfigureAwait(false))
        {
            await _lock.DeleteOneAsync(filter, cancellationToken).ConfigureAwait(false);
            return;
        }

        await InLockTransactionAsync(async (session, ct) =>
        {
            var result = await _lock.DeleteOneAsync(session, filter, cancellationToken: ct).ConfigureAwait(false);
            if (result.DeletedCount == 1)
            {
                await _lock.DeleteOneAsync(session, new BsonDocument { { "_id", FenceId }, { "runId", runId } }, cancellationToken: ct).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException"><paramref name="scope"/> is transactional but isn't a <see cref="MongoExecutionScope"/>.</exception>
    public async Task<bool> FenceLockAsync(string runId, IExecutionScope scope, CancellationToken cancellationToken)
    {
        if (!scope.Transactional)
        {
            throw new ArgumentException("Lock fencing requires a transactional execution scope.", nameof(scope));
        }

        var session = SessionOf(scope) ?? throw new InvalidOperationException("A transactional scope has no MongoDB session.");
        // A transaction's snapshot can predate heartbeats, so check the live lease outside the session. A takeover
        // or unlock also changes the fence document atomically, making the following write conflict if ownership changed.
        var leaseFilter = new BsonDocument
        {
            { "_id", LockId },
            { "runId", runId },
            { "$expr", new BsonDocument("$gte", new BsonArray { "$expiresAt", "$$NOW" }) },
        };
        var lease = await _lock.Find(leaseFilter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }

        var filter = new BsonDocument { { "_id", FenceId }, { "runId", runId } };
        var update = Pipeline(new BsonDocument("$set", new BsonDocument("fencedAt", "$$NOW")));
        var result = await _lock.UpdateOneAsync(session, filter, update, options: null, cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc />
    public async Task<LockInfo?> GetLockAsync(CancellationToken cancellationToken)
    {
        var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(
            new BsonDocument("$match", new BsonDocument("_id", LockId)),
            new BsonDocument("$set", new BsonDocument("expired", Expired)));
        using var cursor = await _lock.AggregateAsync(pipeline, options: null, cancellationToken).ConfigureAwait(false);
        var document = await cursor.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null ? null : ToLock(document);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteLockAsync(bool onlyIfExpired, CancellationToken cancellationToken)
    {
        var filter = new BsonDocument("_id", LockId);
        if (onlyIfExpired)
        {
            filter.Add("$expr", Expired);
        }

        if (!await SupportsTransactionsAsync(cancellationToken).ConfigureAwait(false))
        {
            var result = await _lock.DeleteOneAsync(filter, cancellationToken).ConfigureAwait(false);
            return result.DeletedCount == 1;
        }

        return await InLockTransactionAsync(async (session, ct) =>
        {
            var removed = await _lock.FindOneAndDeleteAsync(session, filter, cancellationToken: ct).ConfigureAwait(false);
            if (removed is null)
            {
                return false;
            }

            var fenceFilter = new BsonDocument("_id", FenceId);
            if (GetString(removed, "runId") is { } runId)
            {
                fenceFilter.Add("runId", runId);
            }

            await _lock.DeleteOneAsync(session, fenceFilter, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SupportsTransactionsAsync(CancellationToken cancellationToken)
    {
        if (_supportsTransactions is { } supported)
        {
            return supported;
        }

        var hello = await _database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
        var result = hello.Contains("setName") || hello.TryGetValue("msg", out var msg) && msg.IsString && msg.AsString == "isdbgrid";
        _supportsTransactions = result;
        return result;
    }

    private async Task<T> InLockTransactionAsync<T>(
        Func<IClientSessionHandle, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        using var session = await _database.Client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return await session.WithTransactionAsync(operation,
            new TransactionOptions(readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary, writeConcern: WriteConcern.WMajority),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the lock document's <c>expiresAt</c> is before the server's current time.</summary>
    private static BsonDocument Expired => new("$lt", new BsonArray { "$expiresAt", "$$NOW" });

    private static BsonDocument ExpiresIn(TimeSpan ttl) => new("$add", new BsonArray { "$$NOW", (long)ttl.TotalMilliseconds });

    private static PipelineUpdateDefinition<BsonDocument> Pipeline(params BsonDocument[] stages) =>
        new(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages));

    private static LockInfo ToLock(BsonDocument document) => new()
    {
        RunId = GetString(document, "runId") ?? "",
        Host = GetString(document, "host"),
        AcquiredAt = document["acquiredAt"].ToUniversalTime(),
        ExpiresAt = document["expiresAt"].ToUniversalTime(),
        Expired = document.TryGetValue("expired", out var expired) && expired.IsBoolean && expired.AsBoolean,
    };

    private static IClientSessionHandle? SessionOf(IExecutionScope? scope) =>
        scope is MongoExecutionScope { Transactional: true } mongoScope ? mongoScope.Session : null;

    private static BsonDocument ToDocument(StoredMigrationState state)
    {
        var document = new BsonDocument
        {
            { "_id", state.Id },
            { "v", state.V },
            { "name", state.Name },
            { "source", state.Source },
            { "origin", state.Origin },
            { "checksum", state.Checksum },
            { "state", state.State },
            { "direction", state.Direction },
            { "batch", state.Batch },
            { "transactional", state.Transactional },
        };
        AddIfNotNull(document, "appliedAt", state.AppliedAt);
        document.Add("updatedAt", state.UpdatedAt);
        AddIfNotNull(document, "durationMs", state.DurationMs);
        document.Add("runId", state.RunId);
        AddIfNotNull(document, "error", state.Error);
        document.Add("appliedBy", ToDocument(state.AppliedBy));
        MigrationOutputMapper.Write(document, state.Output);
        return document;
    }

    private static BsonDocument ToDocument(StoredCollectionState state)
    {
        var document = new BsonDocument
        {
            { "_id", state.Name },
            { "v", state.V },
            { "source", state.Source },
            { "origin", state.Origin },
            { "declaration", state.Declaration },
        };
        AddIfNotNull(document, "previousDeclaration", state.PreviousDeclaration);
        AddIfNotNull(document, "replacedAt", state.ReplacedAt);
        document.Add("reconciledAt", state.ReconciledAt);
        AddIfNotNull(document, "durationMs", state.DurationMs);
        document.Add("runId", state.RunId);
        document.Add("appliedBy", ToDocument(state.AppliedBy));
        document.Add("hidden", new BsonDocument(state.Hidden.Select(h => new BsonElement(h.Key, h.Value))));
        MigrationOutputMapper.Write(document, state.Output);
        return document;
    }

    private static BsonDocument ToDocument(Provenance provenance)
    {
        var document = new BsonDocument
        {
            { "host", provenance.Host },
            { "user", provenance.User },
        };
        AddIfNotNull(document, "tool", provenance.Tool);
        document.Add("library", provenance.Library);
        document.Add("driver", provenance.Driver);
        document.Add("runtime", provenance.Runtime);
        return document;
    }

    private static StoredCollectionState ToCollectionState(BsonDocument d) => new()
    {
        Name = d["_id"].ToString()!,
        V = d.TryGetValue("v", out var v) && v.IsNumeric ? v.ToInt32() : 1,
        Source = GetString(d, "source") ?? "",
        Origin = GetString(d, "origin") ?? "",
        Declaration = GetString(d, "declaration") ?? "",
        PreviousDeclaration = GetString(d, "previousDeclaration"),
        ReplacedAt = d.TryGetValue("replacedAt", out var replacedAt) && replacedAt.IsValidDateTime ? replacedAt.ToUniversalTime() : null,
        ReconciledAt = d.TryGetValue("reconciledAt", out var reconciledAt) && reconciledAt.IsValidDateTime ? reconciledAt.ToUniversalTime() : default,
        DurationMs = d.TryGetValue("durationMs", out var duration) && duration.IsNumeric ? duration.ToInt64() : null,
        RunId = GetString(d, "runId") ?? "",
        AppliedBy = ToProvenance(d),
        Hidden = d.TryGetValue("hidden", out var hidden) && hidden.IsBsonDocument
            ? hidden.AsBsonDocument.Where(h => h.Value.IsValidDateTime).ToDictionary(h => h.Name, h => h.Value.ToUniversalTime(), StringComparer.Ordinal)
            : new Dictionary<string, DateTime>(StringComparer.Ordinal),
        Output = MigrationOutputMapper.Read(d),
    };

    private static Provenance ToProvenance(BsonDocument d)
    {
        var appliedBy = d.TryGetValue("appliedBy", out var by) && by.IsBsonDocument ? by.AsBsonDocument : new BsonDocument();
        return new Provenance
        {
            Host = GetString(appliedBy, "host") ?? "",
            User = GetString(appliedBy, "user") ?? "",
            Tool = GetString(appliedBy, "tool"),
            Library = GetString(appliedBy, "library") ?? "",
            Driver = GetString(appliedBy, "driver") ?? "",
            Runtime = GetString(appliedBy, "runtime") ?? "",
        };
    }

    private static StoredMigrationState ToState(BsonDocument d)
    {
        return new StoredMigrationState
        {
            Id = d["_id"].ToString()!,
            V = d.TryGetValue("v", out var v) && v.IsNumeric ? v.ToInt32() : 1,
            Name = GetString(d, "name") ?? "",
            Source = GetString(d, "source") ?? "",
            Origin = GetString(d, "origin") ?? "",
            Checksum = GetString(d, "checksum") ?? "",
            State = GetString(d, "state") ?? "",
            Direction = GetString(d, "direction") ?? "up",
            Batch = d.TryGetValue("batch", out var batch) && batch.IsNumeric ? batch.ToInt32() : 0,
            Transactional = d.TryGetValue("transactional", out var tx) && tx.IsBoolean && tx.AsBoolean,
            AppliedAt = d.TryGetValue("appliedAt", out var appliedAt) && appliedAt.IsValidDateTime ? appliedAt.ToUniversalTime() : null,
            UpdatedAt = d.TryGetValue("updatedAt", out var updatedAt) && updatedAt.IsValidDateTime ? updatedAt.ToUniversalTime() : default,
            DurationMs = d.TryGetValue("durationMs", out var duration) && duration.IsNumeric ? duration.ToInt64() : null,
            RunId = GetString(d, "runId") ?? "",
            Error = GetString(d, "error"),
            AppliedBy = ToProvenance(d),
            Output = MigrationOutputMapper.Read(d),
        };
    }

    private static string? GetString(BsonDocument document, string name) =>
        document.TryGetValue(name, out var value) && value.IsString ? value.AsString : null;

    private static void AddIfNotNull(BsonDocument document, string name, object? value)
    {
        switch (value)
        {
            case null:
                return;
            case string s:
                document.Add(name, s);
                break;
            case int i:
                document.Add(name, i);
                break;
            case long l:
                document.Add(name, l);
                break;
            case DateTime dt:
                document.Add(name, dt);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value.GetType(), "Unsupported value type.");
        }
    }
}
