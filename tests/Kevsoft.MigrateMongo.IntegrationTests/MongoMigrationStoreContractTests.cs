using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.MongoDriver;
using Kevsoft.MigrateMongo.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kevsoft.MigrateMongo.IntegrationTests;

/// <summary>
/// The store contract against <see cref="MongoMigrationStore"/>, each test in a database of its own, with scopes from the
/// executor as the engine gets them. Kevsoft.MigrateMongo.Tests runs the same contract against the engine tests' store.
/// </summary>
public sealed class MongoMigrationStoreContractTests(IntegrationEnvironment environment) : MigrationStoreContract
{
    private readonly string _databaseName = "store_contract_" + Guid.NewGuid().ToString("N");
    private MongoDriverBackend? _backend;

    protected override Task<IMigrationStore> CreateStoreAsync()
    {
        _backend = MongoDriverBackend.Create(environment.Client, _databaseName, "_migrations", new NoServices(), NullLoggerFactory.Instance);
        return Task.FromResult<IMigrationStore>(_backend.Store);
    }

    protected override Task<IExecutionScope> BeginAsync(bool transactional) =>
        _backend!.Executor.BeginAsync(transactional, TestContext.Current.CancellationToken);

    public override async ValueTask DisposeAsync()
    {
        await environment.Client.DropDatabaseAsync(_databaseName, TestContext.Current.CancellationToken);
        await base.DisposeAsync();
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
