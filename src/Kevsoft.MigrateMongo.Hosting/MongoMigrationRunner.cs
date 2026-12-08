using System.Reflection;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.MongoDriver;
using Kevsoft.MigrateMongo.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Hosting;

/// <summary>
/// Runs migrations from inside an application. It uses the same engine, state collections and lock as the migrate-mongo
/// tool, so app instances and CLI runs coordinate safely.
/// </summary>
public interface IMongoMigrationRunner
{
    /// <summary>Applies pending migrations, optionally stopping after <paramref name="to"/>.</summary>
    Task<CommandResult> UpAsync(string? to = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports what <see cref="UpAsync"/> would apply without changing anything (no lock, no writes, no migration code
    /// runs). For <c>down</c>, use <see cref="ExecuteAsync"/> with <see cref="CommandArguments.DryRun"/>.
    /// </summary>
    Task<CommandResult> DryRunUpAsync(string? to = null, CancellationToken cancellationToken = default);

    /// <summary>Each migration's state, the collection definitions and how the database compares with them. Changes nothing.</summary>
    Task<CommandResult> StatusAsync(CancellationToken cancellationToken = default);

    /// <summary>What <see cref="UpAsync"/> would do. The exit code is <see cref="ExitCodes.PendingMigrations"/> when there is work.</summary>
    Task<CommandResult> PlanAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks applied migrations against the code (checksums, missing or out-of-order migrations) and the collection definitions. The exit code is <see cref="ExitCodes.ValidationFailed"/> when there are errors.</summary>
    Task<CommandResult> ValidateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Full detail for one migration: its state, the results, notes and operations its last run recorded, and its recent
    /// history (<see cref="CommandResult.Show"/>). <paramref name="id"/> can be a unique prefix.
    /// </summary>
    Task<CommandResult> ShowAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Runs any CLI command (<c>down</c>, <c>mark</c>, <c>baseline</c>, <c>unlock</c>, <c>history</c>, ...).</summary>
    Task<CommandResult> ExecuteAsync(string command, CommandArguments arguments, CancellationToken cancellationToken = default);
}

internal sealed class MongoMigrationRunner(IServiceProvider services, MongoMigrationRegistration registration) : IMongoMigrationRunner
{
    private static readonly string LibraryVersion =
        typeof(MigrationEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(MigrationEngine).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    public Task<CommandResult> UpAsync(string? to = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync("up", new CommandArguments { To = to }, cancellationToken);

    public Task<CommandResult> DryRunUpAsync(string? to = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync("up", new CommandArguments { To = to, DryRun = true }, cancellationToken);

    public Task<CommandResult> StatusAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync("status", new CommandArguments(), cancellationToken);

    public Task<CommandResult> PlanAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync("plan", new CommandArguments(), cancellationToken);

    public Task<CommandResult> ValidateAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync("validate", new CommandArguments(), cancellationToken);

    public Task<CommandResult> ShowAsync(string id, CancellationToken cancellationToken = default) =>
        ExecuteAsync("show", new CommandArguments { Id = id }, cancellationToken);

    public async Task<CommandResult> ExecuteAsync(string command, CommandArguments arguments, CancellationToken cancellationToken = default)
    {
        var options = registration.CreateOptions(services);
        var loggerFactory = services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;
        var logger = loggerFactory.CreateLogger("Kevsoft.MigrateMongo");
        var sink = new LoggerEventSink(logger);
        var engineOptions = CreateEngineOptions(options);
        if (engineOptions.InvalidPolicyMessage() is { } invalidPolicy)
        {
            var failure = new CommandResult { ExitCode = ExitCodes.Failure, Message = invalidPolicy };
            sink.OnEvent(new RunnerEvent { Type = EventTypes.Result, Result = failure });
            return failure;
        }

        var (migrations, collections) = await registration.DiscoverAsync(logger, cancellationToken).ConfigureAwait(false);

        IMongoClient client;
        MongoClient? ownedClient = null;
        using var tunnel = options.Tunnel is { } tunnelConfig && options.TunnelProvider is { } provider && options.ConnectionString is { } url
            ? await provider.OpenAsync(
                tunnelConfig,
                url,
                new MongoTunnelOptions { DriverVersion = MongoDriverBackend.DriverVersion, Warn = m => Log.Message(logger, LogLevel.Warning, m) },
                cancellationToken).ConfigureAwait(false)
            : null;
        if (tunnel is not null)
        {
            Log.TunnelOpened(logger, tunnel.Description);
        }

        if ((tunnel?.MongoUrl ?? options.ConnectionString) is { } connectionString)
        {
            MongoClientSettings settings;
            try
            {
                settings = MongoClientSettings.FromConnectionString(connectionString);
            }
            catch (MongoConfigurationException e)
            {
                // Validation checks the configured connection string, so this is one a tunnel made.
                var reason = Redact.DriverReason(e.Message, connectionString) is { } shown
                    ? ": " + shown
                    : "; the driver's reason is left out because it includes a secret from it.";
                throw new ConfigException(
                    $"{nameof(MongoMigrationOptions)}.{nameof(MongoMigrationOptions.ConnectionString)} is not a valid MongoDB connection string " +
                    $"through the tunnel ({Redact.ConnectionString(connectionString)}){reason}");
            }

            settings.ApplicationName ??= "Kevsoft.MigrateMongo";
            var created = new MongoClient(settings);
            client = created;
            ownedClient = created;
        }
        else
        {
            client = services.GetService<IMongoClient>()
                     ?? throw new InvalidOperationException(
                         $"Set {nameof(MongoMigrationOptions)}.{nameof(MongoMigrationOptions.ConnectionString)} or register an IMongoClient in the service collection.");
        }

        try
        {
            // A scope per run, so migrations can depend on scoped services.
            var scope = services.CreateAsyncScope();
            await using var disposeScope = scope.ConfigureAwait(false);
            var backend = MongoDriverBackend.Create(client, options.DatabaseName, options.StateCollection, scope.ServiceProvider, loggerFactory);
            var engine = new MigrationEngine(backend.Store, backend.Executor, migrations, engineOptions, sink, collections: collections);
            var result = await engine.ExecuteAsync(command, arguments, cancellationToken).ConfigureAwait(false);
            // The outcome and its warnings (e.g. checksum warnings with OnChecksumMismatch.Warn) go to the log too.
            sink.OnEvent(new RunnerEvent { Type = EventTypes.Result, Result = result });
            return result;
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }

    private EngineOptions CreateEngineOptions(MongoMigrationOptions options)
    {
        var host = services.GetService<IHostEnvironment>();
        return new EngineOptions
        {
            LockTtl = options.LockTtl,
            LockWaitTimeout = options.LockWaitTimeout,
            OnChecksumMismatch = options.OnChecksumMismatch switch
            {
                ChecksumMismatchBehavior.Warn => "warn",
                ChecksumMismatchBehavior.Ignore => "ignore",
                _ => "fail",
            },
            Transaction = options.Transaction switch
            {
                TransactionMode.Always => "always",
                TransactionMode.Never => "never",
                _ => "auto",
            },
            AllowOutOfOrder = options.AllowOutOfOrder,
            TransactionRetryTimeout = options.TransactionRetryTimeout,
            Environment = options.Environment ?? host?.EnvironmentName,
            CaptureStatements = options.CaptureStatements,
            ResultsMaxBytes = options.ResultsMaxBytes,
            IndexesPrune = options.IndexPrune.ToString().ToLowerInvariant(),
            IndexesOnRebuild = options.IndexRebuild,
            IndexesDropHiddenAfter = options.DropHiddenIndexesAfter,
            IndexesSupersededWindow = options.SupersededDefinitionWindow,
            SearchIndexesPrune = options.SearchIndexPrune.ToString().ToLowerInvariant(),
            SearchIndexesWaitForReady = options.WaitForSearchIndexes,
            SearchIndexesWaitTimeout = options.SearchIndexWaitTimeout,
            CollectionsOnConvertToCapped = options.ConvertToCapped.ToString().ToLowerInvariant(),
            CollectionsOnUnchangeable = options.OnUnchangeable.ToString().ToLowerInvariant(),
            CollectionsPrune = options.CollectionPrune.ToString().ToLowerInvariant(),
            CollectionsIgnore = [.. options.CollectionIgnore],
            ValidatorsPrune = options.ValidatorPrune.ToString().ToLowerInvariant(),
            ValidatorsOnInvalidDocuments = options.OnInvalidDocuments,
            ValidatorsCountInvalidDocuments = options.CountInvalidDocuments,
            Provenance = new Provenance
            {
                Host = System.Environment.MachineName,
                User = System.Environment.UserName,
                Tool = "app/" + (host?.ApplicationName ?? Assembly.GetEntryAssembly()?.GetName().Name ?? "unknown"),
                Library = LibraryVersion,
                Driver = MongoDriverBackend.DriverVersion,
                Runtime = System.Environment.Version.ToString(),
            },
        };
    }
}
