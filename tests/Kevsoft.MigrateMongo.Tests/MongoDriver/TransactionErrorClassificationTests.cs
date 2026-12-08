using System.Net;
using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.MongoDriver;
using Kevsoft.MigrateMongo.Tests.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.MongoDriver;

/// <summary>
/// How <see cref="MongoMigrationExecutor.ClassifyTransactionError"/> reads the exceptions the driver throws (built with
/// the driver's own types, labelled as a server or the driver labels them) and the ways they reach it: wrapped by the
/// engine, by a migration, or in an <see cref="AggregateException"/>. The engine retries the whole transaction on
/// <see cref="TransactionErrorKind.Transient"/>, just the commit on <see cref="TransactionErrorKind.UnknownCommitResult"/>,
/// and nothing else.
/// </summary>
public sealed class TransactionErrorClassificationTests
{
    private const string Transient = "TransientTransactionError";
    private const string UnknownCommit = "UnknownTransactionCommitResult";

    private static readonly ConnectionId Connection = new(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));

    private static readonly BsonDocument Command = new("commitTransaction", 1);

    private readonly MongoMigrationExecutor _executor = new(
        DriverFake.Of<IMongoClient>(_ => throw new NotSupportedException()),
        DriverFake.Of<IMongoDatabase>(_ => throw new NotSupportedException()),
        new ServiceCollection().BuildServiceProvider(),
        NullLoggerFactory.Instance);

    public static TheoryData<string, Exception, TransactionErrorKind> Cases() => new()
    {
        // Labels the server sends with a command's error, which the driver copies onto the exception.
        { "a write conflict in a transaction", CommandError(112, "WriteConflict", Transient), TransactionErrorKind.Transient },
        { "a commit whose result is unknown", CommandError(50, "MaxTimeMSExpired", UnknownCommit), TransactionErrorKind.UnknownCommitResult },
        { "a command error with no label", CommandError(11000, "DuplicateKey"), TransactionErrorKind.None },
        { "a not-primary error in a transaction", NotPrimary(Transient), TransactionErrorKind.Transient },
        { "a not-primary error with no label", NotPrimary(), TransactionErrorKind.None },
        { "both labels: the whole transaction is retried", CommandError(91, "ShutdownInProgress", Transient, UnknownCommit), TransactionErrorKind.Transient },

        // Write concern errors: the driver labels a commit's UnknownTransactionCommitResult unless retrying can't help.
        { "a commit's write concern timeout", WriteConcernError(64, UnknownCommit), TransactionErrorKind.UnknownCommitResult },
        { "an unsatisfiable write concern", WriteConcernError(100), TransactionErrorKind.None },

        // Errors the driver labels itself: a network error inside a transaction is transient.
        { "a network error in a transaction", Labelled(new MongoConnectionException(Connection, "connection reset"), Transient), TransactionErrorKind.Transient },
        { "a network error outside a transaction", new MongoConnectionException(Connection, "connection reset"), TransactionErrorKind.None },
        { "a server selection timeout", new TimeoutException("A timeout occurred after 30000ms selecting a server"), TransactionErrorKind.None },
        { "an operation exceeding maxTimeMS", new MongoExecutionTimeoutException(Connection, "operation exceeded time limit"), TransactionErrorKind.None },

        // How errors reach the engine: from a migration, wrapped by the executor, a migration or an AggregateException.
        { "wrapped by the executor", Executor(CommandError(112, "WriteConflict", Transient)), TransactionErrorKind.Transient },
        { "wrapped by a migration", new InvalidOperationException("Couldn't update orders", CommandError(112, "WriteConflict", Transient)), TransactionErrorKind.Transient },
        { "wrapped twice", Executor(new InvalidOperationException("x", NotPrimary(Transient))), TransactionErrorKind.Transient },
        { "a commit wrapped by the executor", Executor(WriteConcernError(64, UnknownCommit)), TransactionErrorKind.UnknownCommitResult },
        { "an AggregateException of one", new AggregateException(CommandError(112, "WriteConflict", Transient)), TransactionErrorKind.Transient },
        { "an AggregateException of one, wrapped", Executor(new AggregateException(NotPrimary(Transient))), TransactionErrorKind.Transient },
        { "an AggregateException of one with no label", new AggregateException(CommandError(11000, "DuplicateKey")), TransactionErrorKind.None },
        { "an AggregateException of several, all transient", new AggregateException(CommandError(112, "WriteConflict", Transient), NotPrimary(Transient)), TransactionErrorKind.Transient },
        // Its InnerException is the first of them, which used to decide: the order mustn't matter.
        { "an AggregateException of a transient error then another", new AggregateException(CommandError(112, "WriteConflict", Transient), new InvalidOperationException()), TransactionErrorKind.None },
        { "an AggregateException of an error then a transient one", new AggregateException(new InvalidOperationException(), CommandError(112, "WriteConflict", Transient)), TransactionErrorKind.None },
        { "an AggregateException of different kinds", new AggregateException(CommandError(112, "WriteConflict", Transient), WriteConcernError(64, UnknownCommit)), TransactionErrorKind.None },
        { "an empty AggregateException", new AggregateException(), TransactionErrorKind.None },

        // Cancellation itself isn't retryable. Labels are still read through it: whether a cancelled run is retried is
        // the engine's decision (it checks its own token first), and a cancelled commit whose result is unknown is
        // reported as possibly applied rather than as rolled back.
        { "cancellation", new OperationCanceledException(), TransactionErrorKind.None },
        { "cancellation wrapped by the executor", Executor(new OperationCanceledException()), TransactionErrorKind.None },
        { "cancellation of a transient failure", new OperationCanceledException("cancelled", CommandError(112, "WriteConflict", Transient)), TransactionErrorKind.Transient },
        { "a cancelled commit whose result is unknown", new TaskCanceledException("cancelled", WriteConcernError(64, UnknownCommit)), TransactionErrorKind.UnknownCommitResult },

        // Anything else.
        { "a plain exception", new InvalidOperationException("boom"), TransactionErrorKind.None },
        { "a migration's error wrapped by the executor", Executor(new InvalidOperationException("boom")), TransactionErrorKind.None },
        { "an executor error with nothing inside", Executor(new InvalidOperationException()), TransactionErrorKind.None },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Classifies(string description, Exception exception, TransactionErrorKind expected) =>
        _executor.ClassifyTransactionError(exception).ShouldBe(expected, description);

    /// <summary>How <see cref="MongoMigrationExecutor.ExecuteAsync"/> wraps a migration's failure.</summary>
    private static MigrationExecutionException Executor(Exception inner) => new(output: null, inner);

    private static MongoCommandException CommandError(int code, string codeName, params string[] labels) =>
        new(Connection, $"Command failed: {codeName}", Command, Response(code, codeName, labels));

    private static MongoNotPrimaryException NotPrimary(params string[] labels) =>
        new(Connection, Command, Response(10107, "NotWritablePrimary", labels));

    /// <summary>A commit that succeeded but whose write concern failed, as <c>commitTransaction</c> reports it.</summary>
    private static MongoWriteConcernException WriteConcernError(int code, params string[] labels)
    {
        var response = new BsonDocument
        {
            { "ok", 1 },
            { "writeConcernError", new BsonDocument { { "code", code }, { "errmsg", "waiting for replication timed out" } } },
        };
        if (labels.Length > 0)
        {
            response["errorLabels"] = new BsonArray(labels);
        }

        return new MongoWriteConcernException(Connection, "Write concern error", new WriteConcernResult(response));
    }

    private static BsonDocument Response(int code, string codeName, string[] labels)
    {
        var response = new BsonDocument { { "ok", 0 }, { "code", code }, { "codeName", codeName }, { "errmsg", codeName } };
        if (labels.Length > 0)
        {
            response["errorLabels"] = new BsonArray(labels);
        }

        return response;
    }

    private static T Labelled<T>(T exception, string label)
        where T : MongoException
    {
        exception.AddErrorLabel(label);
        return exception;
    }
}
