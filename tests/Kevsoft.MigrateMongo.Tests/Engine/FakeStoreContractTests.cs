using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Testing;

namespace Kevsoft.MigrateMongo.Tests.Engine;

/// <summary>
/// The store contract against <see cref="FakeStore"/>, the store the engine's tests use. Kevsoft.MigrateMongo.IntegrationTests
/// runs the same contract against MongoMigrationStore, so the two can't drift apart.
/// </summary>
public sealed class FakeStoreContractTests : MigrationStoreContract
{
    protected override Task<IMigrationStore> CreateStoreAsync() => Task.FromResult<IMigrationStore>(new FakeStore());

    protected override Task<IExecutionScope> BeginAsync(bool transactional) => Task.FromResult<IExecutionScope>(new FakeScope(transactional));
}
