namespace Kevsoft.MigrateMongo.Config;

/// <summary>The settings as they're named in <c>migrate-mongo.yaml</c>.</summary>
internal sealed class ConfigFileNames : ISettingNames
{
    public static readonly ConfigFileNames Instance = new();

    private ConfigFileNames()
    {
    }

    public string Name(Setting setting) => setting switch
    {
        Setting.DatabaseName => "'mongodb.databaseName'",
        Setting.StateCollection => "'stateCollection'",
        Setting.LockTtl => "'lockTtl'",
        Setting.LockWaitTimeout => "'lockWaitTimeout'",
        Setting.TransactionRetryTimeout => "'transactionRetryTimeout'",
        Setting.ResultsMaxBytes => "'results.maxBytes'",
        Setting.IndexesDropHiddenAfter => "'indexes.dropHiddenAfter'",
        Setting.IndexesSupersededWindow => "'indexes.supersededWindow'",
        Setting.SearchIndexesWaitTimeout => "'searchIndexes.waitTimeout'",
        Setting.Tunnel => "'tunnel'",
        Setting.TunnelHost => "'tunnel.host'",
        Setting.TunnelPort => "'tunnel.port'",
        Setting.TunnelUser => "'tunnel.user'",
        Setting.TunnelPassword => "'tunnel.password'",
        Setting.TunnelPrivateKey => "'tunnel.privateKey'",
        Setting.TunnelPrivateKeyPath => "'tunnel.privateKeyPath'",
        Setting.TunnelHostKeyFingerprint => "'tunnel.hostKeyFingerprint'",
        Setting.TunnelMode => "'tunnel.mode'",
        _ => throw new ArgumentOutOfRangeException(nameof(setting), setting, null),
    };

    public string NotSet(Setting setting) => $"{Name(setting)} is not set in the config file.";
}
