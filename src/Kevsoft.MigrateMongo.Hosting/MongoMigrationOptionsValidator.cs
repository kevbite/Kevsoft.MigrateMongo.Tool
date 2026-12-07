using Kevsoft.MigrateMongo.Config;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Hosting;

/// <summary>
/// Checks <see cref="MongoMigrationOptions"/> against the rules the CLI's config file follows (<see cref="SettingRules"/>),
/// plus what only applies in-app. Runs when the host starts (<c>ValidateOnStart</c>) and whenever the options are created.
/// </summary>
internal sealed class MongoMigrationOptionsValidator : IValidateOptions<MongoMigrationOptions>
{
    private const string Options = nameof(MongoMigrationOptions);

    public ValidateOptionsResult Validate(string? name, MongoMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.ConnectionString is { } connectionString && !IsConnectionString(connectionString))
        {
            // The connection string isn't quoted: it can hold a password.
            errors.Add($"{Options}.{nameof(MongoMigrationOptions.ConnectionString)} is not a valid MongoDB connection string.");
        }

        if (options.Tunnel is not null && options.ConnectionString is null)
        {
            errors.Add($"{Options}.{nameof(MongoMigrationOptions.Tunnel)} needs {Options}.{nameof(MongoMigrationOptions.ConnectionString)}; a registered IMongoClient can't be tunnelled.");
        }

        if (options.Tunnel is not null && options.TunnelProvider is null)
        {
            errors.Add($"{Options}.{nameof(MongoMigrationOptions.Tunnel)} needs a {Options}.{nameof(MongoMigrationOptions.TunnelProvider)}: " +
                       "add the Kevsoft.MigrateMongo.Tunnel package and set `TunnelProvider = new SshTunnelProvider()`.");
        }

        var values = new SettingValues(
            options.DatabaseName,
            options.StateCollection,
            options.LockTtl,
            options.LockWaitTimeout,
            options.TransactionRetryTimeout,
            options.ResultsMaxBytes,
            options.DropHiddenIndexesAfter,
            options.SupersededDefinitionWindow,
            options.SearchIndexWaitTimeout);
        errors.AddRange(SettingRules.Check(values, OptionNames.Instance));
        if (options.Tunnel is { } tunnel)
        {
            errors.AddRange(SettingRules.CheckTunnel(tunnel, OptionNames.Instance));
        }

        if (errors.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        // Named migrations (AddMongoMigrations(name, ...)) say which they are.
        return ValidateOptionsResult.Fail(string.IsNullOrEmpty(name) ? errors : errors.Select(e => $"Migrations '{name}': {e}"));
    }

    // Parsing only: a mongodb+srv:// string isn't looked up until a client connects.
    private static bool IsConnectionString(string connectionString)
    {
        try
        {
            _ = new MongoUrl(connectionString);
            return true;
        }
        catch (Exception e) when (e is MongoConfigurationException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    /// <summary>The settings as they're named on <see cref="MongoMigrationOptions"/>.</summary>
    private sealed class OptionNames : ISettingNames
    {
        public static readonly OptionNames Instance = new();

        private const string Tunnel = $"{Options}.{nameof(MongoMigrationOptions.Tunnel)}";

        public string Name(Setting setting) => setting switch
        {
            Setting.DatabaseName => $"{Options}.{nameof(MongoMigrationOptions.DatabaseName)}",
            Setting.StateCollection => $"{Options}.{nameof(MongoMigrationOptions.StateCollection)}",
            Setting.LockTtl => $"{Options}.{nameof(MongoMigrationOptions.LockTtl)}",
            Setting.LockWaitTimeout => $"{Options}.{nameof(MongoMigrationOptions.LockWaitTimeout)}",
            Setting.TransactionRetryTimeout => $"{Options}.{nameof(MongoMigrationOptions.TransactionRetryTimeout)}",
            Setting.ResultsMaxBytes => $"{Options}.{nameof(MongoMigrationOptions.ResultsMaxBytes)}",
            Setting.IndexesDropHiddenAfter => $"{Options}.{nameof(MongoMigrationOptions.DropHiddenIndexesAfter)}",
            Setting.IndexesSupersededWindow => $"{Options}.{nameof(MongoMigrationOptions.SupersededDefinitionWindow)}",
            Setting.SearchIndexesWaitTimeout => $"{Options}.{nameof(MongoMigrationOptions.SearchIndexWaitTimeout)}",
            Setting.Tunnel => Tunnel,
            Setting.TunnelHost => $"{Tunnel}.{nameof(TunnelConfig.Host)}",
            Setting.TunnelPort => $"{Tunnel}.{nameof(TunnelConfig.Port)}",
            Setting.TunnelUser => $"{Tunnel}.{nameof(TunnelConfig.User)}",
            Setting.TunnelPassword => $"{Tunnel}.{nameof(TunnelConfig.Password)}",
            Setting.TunnelPrivateKey => $"{Tunnel}.{nameof(TunnelConfig.PrivateKey)}",
            Setting.TunnelPrivateKeyPath => $"{Tunnel}.{nameof(TunnelConfig.PrivateKeyPath)}",
            Setting.TunnelHostKeyFingerprint => $"{Tunnel}.{nameof(TunnelConfig.HostKeyFingerprint)}",
            Setting.TunnelMode => $"{Tunnel}.{nameof(TunnelConfig.Mode)}",
            _ => throw new ArgumentOutOfRangeException(nameof(setting), setting, null),
        };

        public string NotSet(Setting setting) => $"{Name(setting)} is required.";
    }
}
