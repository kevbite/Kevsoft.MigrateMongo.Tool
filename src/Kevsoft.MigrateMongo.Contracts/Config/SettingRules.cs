namespace Kevsoft.MigrateMongo.Config;

/// <summary>A setting both the CLI's config file and Hosting's <c>MongoMigrationOptions</c> have.</summary>
internal enum Setting
{
    DatabaseName,
    StateCollection,
    LockTtl,
    LockWaitTimeout,
    TransactionRetryTimeout,
    ResultsMaxBytes,
    IndexesDropHiddenAfter,
    IndexesSupersededWindow,
    SearchIndexesWaitTimeout,
    Tunnel,
    TunnelHost,
    TunnelPort,
    TunnelUser,
    TunnelPassword,
    TunnelPrivateKey,
    TunnelPrivateKeyPath,
    TunnelHostKeyFingerprint,
    TunnelMode,
}

/// <summary>How one kind of user names the settings, so a problem is reported in terms of what they set.</summary>
internal interface ISettingNames
{
    /// <summary>The setting's name, e.g. <c>'lockTtl'</c> in a config file or <c>MongoMigrationOptions.LockTtl</c> in code.</summary>
    string Name(Setting setting);

    /// <summary>The problem when a required setting isn't set.</summary>
    string NotSet(Setting setting);
}

/// <summary>The values <see cref="SettingRules.Check"/> checks, however they were set.</summary>
internal readonly record struct SettingValues(
    string DatabaseName,
    string StateCollection,
    TimeSpan LockTtl,
    TimeSpan LockWaitTimeout,
    TimeSpan TransactionRetryTimeout,
    int ResultsMaxBytes,
    TimeSpan IndexesDropHiddenAfter,
    TimeSpan IndexesSupersededWindow,
    TimeSpan SearchIndexesWaitTimeout);

/// <summary>
/// The rules settings have to follow, shared by the CLI (the config file) and Hosting (<c>MongoMigrationOptions</c>) so both
/// accept and refuse the same values. Each problem is reported with the names that kind of user sets.
/// </summary>
internal static class SettingRules
{
    /// <summary>
    /// The shortest lock TTL. The lock is renewed every third of it and given up when a third is left, so a shorter one
    /// would leave a renewal well under a second to answer.
    /// </summary>
    public static readonly TimeSpan MinimumLockTtl = TimeSpan.FromSeconds(3);

    /// <summary>The problems with <paramref name="values"/>, in the order the settings are listed; empty if there are none.</summary>
    public static List<string> Check(SettingValues values, ISettingNames names)
    {
        var errors = new List<string>();
        Required(values.DatabaseName, Setting.DatabaseName);
        Required(values.StateCollection, Setting.StateCollection);
        if (values.LockTtl < MinimumLockTtl)
        {
            errors.Add($"{names.Name(Setting.LockTtl)} must be at least 3 seconds.");
        }

        NotNegative(values.LockWaitTimeout, Setting.LockWaitTimeout);
        NotNegative(values.TransactionRetryTimeout, Setting.TransactionRetryTimeout);
        if (values.ResultsMaxBytes < 1)
        {
            errors.Add($"{names.Name(Setting.ResultsMaxBytes)} must be positive.");
        }

        NotNegative(values.IndexesDropHiddenAfter, Setting.IndexesDropHiddenAfter);
        NotNegative(values.IndexesSupersededWindow, Setting.IndexesSupersededWindow);
        NotNegative(values.SearchIndexesWaitTimeout, Setting.SearchIndexesWaitTimeout);
        return errors;

        void Required(string value, Setting setting)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                errors.Add(names.NotSet(setting));
            }
        }

        void NotNegative(TimeSpan value, Setting setting)
        {
            if (value < TimeSpan.Zero)
            {
                errors.Add($"{names.Name(setting)} must not be negative.");
            }
        }
    }

    /// <summary>The problems with an SSH tunnel's settings; empty if there are none.</summary>
    public static List<string> CheckTunnel(TunnelConfig tunnel, ISettingNames names)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(tunnel.Host))
        {
            errors.Add(names.NotSet(Setting.TunnelHost));
        }

        if (string.IsNullOrWhiteSpace(tunnel.User))
        {
            errors.Add(names.NotSet(Setting.TunnelUser));
        }

        if (tunnel.Port is < 1 or > 65535)
        {
            errors.Add($"{names.Name(Setting.TunnelPort)} must be between 1 and 65535.");
        }

        if (string.IsNullOrEmpty(tunnel.Password) && string.IsNullOrEmpty(tunnel.PrivateKey) && string.IsNullOrEmpty(tunnel.PrivateKeyPath))
        {
            errors.Add($"{names.Name(Setting.Tunnel)} needs one of {names.Name(Setting.TunnelPassword)}, " +
                       $"{names.Name(Setting.TunnelPrivateKey)} or {names.Name(Setting.TunnelPrivateKeyPath)}.");
        }

        if (!string.IsNullOrEmpty(tunnel.PrivateKey) && !string.IsNullOrEmpty(tunnel.PrivateKeyPath))
        {
            errors.Add($"{names.Name(Setting.Tunnel)} can't have both {names.Name(Setting.TunnelPrivateKey)} and {names.Name(Setting.TunnelPrivateKeyPath)}.");
        }

        if (!string.IsNullOrEmpty(tunnel.HostKeyFingerprint) && !tunnel.HostKeyFingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
        {
            errors.Add($"{names.Name(Setting.TunnelHostKeyFingerprint)} must be a SHA256 fingerprint as printed by 'ssh-keygen -lf', e.g. 'SHA256:abc...'.");
        }

        if (tunnel.Mode is not (TunnelConfig.SocksMode or TunnelConfig.LocalMode))
        {
            errors.Add($"{names.Name(Setting.TunnelMode)} must be '{TunnelConfig.SocksMode}' or '{TunnelConfig.LocalMode}' but was '{tunnel.Mode}'.");
        }

        return errors;
    }
}
