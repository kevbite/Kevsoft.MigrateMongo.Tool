using Kevsoft.MigrateMongo.Config;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Config;

public sealed class ConfigLoaderTests
{
    private static readonly Dictionary<string, string> Variables = new()
    {
        ["MONGODB_URL"] = "mongodb://local:27017",
        ["PROD_MONGODB_URL"] = "mongodb://prod:27017",
    };

    private static string? Env(string name) => Variables.GetValueOrDefault(name);

    private const string Yaml = """
        project: src/MyApp.Migrations
        mongodb:
          url: ${MONGODB_URL}
          databaseName: myapp
        lockTtl: 120
        transaction: never
        environments:
          prod:
            mongodb:
              url: ${PROD_MONGODB_URL}
            lockWaitTimeout: 5
        """;

    [Fact]
    public void Loads_settings_and_interpolates_environment_variables()
    {
        var config = ConfigLoader.Load(Yaml, environment: null, Env);

        config.Project.ShouldBe("src/MyApp.Migrations");
        config.MongoUrl.ShouldBe("mongodb://local:27017");
        config.DatabaseName.ShouldBe("myapp");
        config.LockTtlSeconds.ShouldBe(120);
        config.LockWaitTimeoutSeconds.ShouldBe(60);
        config.Transaction.ShouldBe("never");
        config.OnChecksumMismatch.ShouldBe("fail");
        config.StateCollection.ShouldBe("_migrations");
        config.Environment.ShouldBeNull();
    }

    [Fact]
    public void Environment_overlay_is_merged_over_the_base_settings()
    {
        var config = ConfigLoader.Load(Yaml, "prod", Env);

        config.MongoUrl.ShouldBe("mongodb://prod:27017");
        config.DatabaseName.ShouldBe("myapp");
        config.LockTtlSeconds.ShouldBe(120);
        config.LockWaitTimeoutSeconds.ShouldBe(5);
        config.Environment.ShouldBe("prod");
    }

    [Fact]
    public void Variables_only_needed_by_the_base_settings_are_not_required_when_overridden()
    {
        var config = ConfigLoader.Load(Yaml, "prod", name => name == "PROD_MONGODB_URL" ? "mongodb://prod" : null);

        config.MongoUrl.ShouldBe("mongodb://prod");
    }

    [Fact]
    public void Unknown_environment_is_an_error()
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load(Yaml, "staging", Env)).Message.ShouldContain("staging");
    }

    [Fact]
    public void Every_environment_is_checked_for_unknown_settings_whichever_is_selected()
    {
        const string yaml = """
            mongodb:
              url: mongodb://local:27017
              databaseName: myapp
            environments:
              prod:
                lockWaitTimeout: 5
              staging:
                mongodb:
                  uri: ${STAGING_MONGODB_URL}
            """;

        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, "prod", Env)).Message
            .ShouldBe("Unknown config setting 'environments.staging.mongodb.uri'.");
        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, null, Env)).Message
            .ShouldBe("Unknown config setting 'environments.staging.mongodb.uri'.");
    }

    [Fact]
    public void An_environment_with_nothing_under_it_uses_the_top_level_settings()
    {
        var config = ConfigLoader.Load("mongodb:\n  url: mongodb://local\n  databaseName: app\nenvironments:\n  local:\n", "local", Env);

        config.Environment.ShouldBe("local");
        config.MongoUrl.ShouldBe("mongodb://local");
    }

    [Fact]
    public void Missing_environment_variable_is_an_error()
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load(Yaml, null, _ => null)).Message.ShouldContain("MONGODB_URL");
    }

    [Fact]
    public void Project_only_loading_does_not_need_connection_variables()
    {
        var config = ConfigLoader.Load(Yaml, null, _ => null, projectOnly: true);

        config.Project.ShouldBe("src/MyApp.Migrations");
    }

    [Fact]
    public void Default_value_is_used_when_the_variable_is_not_set()
    {
        var config = ConfigLoader.Load("mongodb:\n  url: ${NOPE:-mongodb://fallback}\n  databaseName: db\n", null, _ => null);

        config.MongoUrl.ShouldBe("mongodb://fallback");
    }

    [Fact]
    public void Unterminated_environment_variable_expression_does_not_echo_the_config_value()
    {
        const string connectionString = "mongodb://deploy:sensitive-password${MONGODB_URL";

        var error = Should.Throw<ConfigException>(() => ConfigLoader.Interpolate(connectionString, Env));

        error.Message.ShouldBe("Unterminated environment variable expression in config value.");
        error.Message.ShouldNotContain("sensitive-password");
        error.Message.ShouldNotContain(connectionString);
    }

    [Theory]
    [InlineData("unknownSetting: 1", "unknownSetting")]
    [InlineData("mongodb:\n  uri: x", "mongodb.uri")]
    [InlineData("transaction: sometimes", "transaction")]
    [InlineData("lockTtl: soon", "lockTtl")]
    [InlineData("results:\n  maxSize: 10", "results.maxSize")]
    [InlineData("results: 5", "results")]
    [InlineData("environments: prod", "Config setting 'environments' must be a mapping")]
    [InlineData("environments:\n  prod: mongodb://prod", "Config setting 'environments.prod' must be a mapping")]
    [InlineData("environments:\n  prod:\n    lockTimeout: 5", "environments.prod.lockTimeout")]
    [InlineData("indexes:\n  prune: delete", "prune")]
    [InlineData("indexes:\n  onRebuild: maybe", "onRebuild")]
    [InlineData("indexes:\n  dropAfter: 10", "indexes.dropAfter")]
    [InlineData("indexes: drop", "indexes")]
    [InlineData("searchIndexes:\n  prune: hide", "prune")]
    [InlineData("searchIndexes:\n  wait: true", "searchIndexes.wait")]
    [InlineData("searchIndexes: drop", "searchIndexes")]
    [InlineData("collections:\n  onUnchangeable: ignore", "onUnchangeable")]
    [InlineData("collections:\n  onConvertToCapped: yes", "onConvertToCapped")]
    [InlineData("collections:\n  capped: true", "collections.capped")]
    [InlineData("collections:\n  prune: delete", "prune")]
    [InlineData("collections:\n  ignore:\n    pattern: x", "'ignore' must be a list")]
    [InlineData("validators:\n  prune: drop", "prune")]
    [InlineData("validators:\n  onInvalidDocuments: ignore", "onInvalidDocuments")]
    [InlineData("validators:\n  countInvalidDocuments: sometimes", "countInvalidDocuments")]
    [InlineData("validators:\n  level: strict", "validators.level")]
    public void Invalid_settings_are_reported(string yaml, string expected)
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, null, Env)).Message.ShouldContain(expected);
    }

    [Theory]
    [InlineData("? [a, b]\n: value")]
    [InlineData("mongodb:\n  ? [a, b]\n  : value")]
    [InlineData("? &a [*a]\n: value")] // Contains itself: YamlDotNet before 18.1.2 overflowed the stack (GHSA-r5w3-c3gf-w53h).
    public void Non_scalar_mapping_keys_are_configuration_errors(string yaml)
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, null, Env)).Message
            .ShouldBe("Config mapping keys must be scalars.");
    }

    [Fact]
    public void Transaction_retry_timeout_defaults_to_120_seconds_and_can_be_overridden_per_environment()
    {
        ConfigLoader.Load(Yaml, null, Env).TransactionRetryTimeoutSeconds.ShouldBe(120);

        var config = ConfigLoader.Load("transactionRetryTimeout: 30\nenvironments:\n  prod:\n    transactionRetryTimeout: 0\n", "prod", Env);

        config.TransactionRetryTimeoutSeconds.ShouldBe(0);
        ConfigLoader.Load("transactionRetryTimeout: 30\n", null, Env).TransactionRetryTimeoutSeconds.ShouldBe(30);
    }

    [Fact]
    public void Tunnel_settings_are_loaded_and_interpolated()
    {
        var config = ConfigLoader.Load("""
            tunnel:
              host: bastion.example.com
              port: 2222
              user: deploy
              privateKey: ${SSH_KEY}
              passphrase: secret
              hostKeyFingerprint: SHA256:abc
              mode: local
            """, null, name => name == "SSH_KEY" ? "-----BEGIN KEY-----" : null);

        var tunnel = config.Tunnel.ShouldNotBeNull();
        tunnel.Host.ShouldBe("bastion.example.com");
        tunnel.Port.ShouldBe(2222);
        tunnel.User.ShouldBe("deploy");
        tunnel.PrivateKey.ShouldBe("-----BEGIN KEY-----");
        tunnel.PrivateKeyPath.ShouldBeNull();
        tunnel.Passphrase.ShouldBe("secret");
        tunnel.HostKeyFingerprint.ShouldBe("SHA256:abc");
        tunnel.Mode.ShouldBe("local");
    }

    [Fact]
    public void Tunnel_defaults_to_port_22_and_socks_mode()
    {
        var tunnel = ConfigLoader.Load("tunnel:\n  host: bastion\n  user: deploy\n  password: pw\n", null, Env).Tunnel.ShouldNotBeNull();

        tunnel.Port.ShouldBe(22);
        tunnel.Mode.ShouldBe("socks");
    }

    [Fact]
    public void No_tunnel_section_means_no_tunnel()
    {
        ConfigLoader.Load(Yaml, null, Env).Tunnel.ShouldBeNull();
    }

    [Fact]
    public void Tunnel_can_be_added_by_an_environment_overlay()
    {
        const string yaml = """
            mongodb:
              url: mongodb://db:27017
              databaseName: app
            environments:
              prod:
                tunnel:
                  host: bastion
                  user: deploy
                  password: pw
            """;

        ConfigLoader.Load(yaml, null, Env).Tunnel.ShouldBeNull();
        ConfigLoader.Load(yaml, "prod", Env).Tunnel.ShouldNotBeNull().Host.ShouldBe("bastion");
    }

    [Theory]
    [InlineData("tunnel:\n  user: u\n  password: p", "tunnel.host")]
    [InlineData("tunnel:\n  host: h\n  password: p", "tunnel.user")]
    [InlineData("tunnel:\n  host: h\n  user: u", "password")]
    [InlineData("tunnel:\n  host: h\n  user: u\n  password: p\n  port: 70000", "tunnel.port")]
    [InlineData("tunnel:\n  host: h\n  user: u\n  password: p\n  mode: magic", "mode")]
    [InlineData("tunnel:\n  host: h\n  user: u\n  privateKey: k\n  privateKeyPath: f", "both")]
    [InlineData("tunnel:\n  host: h\n  user: u\n  password: p\n  hostKeyFingerprint: MD5:aa", "SHA256")]
    [InlineData("tunnel:\n  host: h\n  user: u\n  password: p\n  hostname: x", "tunnel.hostname")]
    [InlineData("tunnel: bastion", "tunnel")]
    public void Invalid_tunnel_settings_are_reported(string yaml, string expected)
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, null, Env)).Message.ShouldContain(expected);
    }

    [Fact]
    public void Tunnel_key_paths_are_resolved_relative_to_the_config_file()
    {
        var directory = Directory.CreateTempSubdirectory("mm-config-");
        try
        {
            var path = Path.Combine(directory.FullName, "migrate-mongo.yaml");
            File.WriteAllText(path, "tunnel:\n  host: h\n  user: u\n  privateKeyPath: keys/id_ed25519\n  knownHostsPath: ~/.ssh/known_hosts\n");

            var tunnel = ConfigLoader.LoadFile(path, null, Env).Tunnel.ShouldNotBeNull();

            tunnel.PrivateKeyPath.ShouldBe(Path.Combine(directory.FullName, "keys", "id_ed25519"));
            tunnel.KnownHostsPath.ShouldBe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Results_capture_statements_up_to_64_KB_by_default_and_can_be_changed_per_environment()
    {
        var yaml = Yaml + """

            results:
              maxBytes: 1000
            """;
        yaml = yaml.Replace("lockWaitTimeout: 5", "lockWaitTimeout: 5\n    results:\n      captureStatements: false", StringComparison.Ordinal);

        var defaults = ConfigLoader.Load(Yaml, null, Env);
        defaults.ResultsCaptureStatements.ShouldBeTrue();
        defaults.ResultsMaxBytes.ShouldBe(65536);

        var local = ConfigLoader.Load(yaml, null, Env);
        local.ResultsCaptureStatements.ShouldBeTrue();
        local.ResultsMaxBytes.ShouldBe(1000);

        var prod = ConfigLoader.Load(yaml, "prod", Env);
        prod.ResultsCaptureStatements.ShouldBeFalse();
        prod.ResultsMaxBytes.ShouldBe(1000);
    }

    [Fact]
    public void Unknown_results_settings_in_an_environment_are_reported()
    {
        var yaml = Yaml.Replace("lockWaitTimeout: 5", "lockWaitTimeout: 5\n    results:\n      capture: false", StringComparison.Ordinal);

        Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, "prod", Env)).Message
            .ShouldBe("Unknown config setting 'environments.prod.results.capture'.");
    }

    [Fact]
    public void Index_settings_default_to_report_allow_7_days_and_1_hour_and_can_be_changed_per_environment()
    {
        var yaml = Yaml + """

            indexes:
              prune: hide
              dropHiddenAfter: 86400
              supersededWindow: 600
            """;
        yaml = yaml.Replace("lockWaitTimeout: 5", "lockWaitTimeout: 5\n    indexes:\n      onRebuild: fail", StringComparison.Ordinal);

        var defaults = ConfigLoader.Load(Yaml, null, Env);
        (defaults.IndexesPrune, defaults.IndexesOnRebuild, defaults.IndexesDropHiddenAfterSeconds, defaults.IndexesSupersededWindowSeconds)
            .ShouldBe(("report", "allow", 604800, 3600));

        var local = ConfigLoader.Load(yaml, null, Env);
        (local.IndexesPrune, local.IndexesOnRebuild, local.IndexesDropHiddenAfterSeconds, local.IndexesSupersededWindowSeconds).ShouldBe(("hide", "allow", 86400, 600));

        var prod = ConfigLoader.Load(yaml, "prod", Env);
        (prod.IndexesPrune, prod.IndexesOnRebuild, prod.IndexesDropHiddenAfterSeconds, prod.IndexesSupersededWindowSeconds).ShouldBe(("hide", "fail", 86400, 600));
    }

    [Fact]
    public void Collection_and_validator_settings_default_to_fail_fail_report_warn_count_and_can_be_changed_per_environment()
    {
        var yaml = Yaml + """

            collections:
              onConvertToCapped: allow
              onUnchangeable: skip
            validators:
              prune: remove
              onInvalidDocuments: fail
            """;
        yaml = yaml.Replace("lockWaitTimeout: 5", "lockWaitTimeout: 5\n    validators:\n      countInvalidDocuments: false", StringComparison.Ordinal);

        var defaults = ConfigLoader.Load(Yaml, null, Env);
        (defaults.CollectionsOnConvertToCapped, defaults.CollectionsOnUnchangeable, defaults.ValidatorsPrune, defaults.ValidatorsOnInvalidDocuments, defaults.ValidatorsCountInvalidDocuments)
            .ShouldBe(("fail", "fail", "report", "warn", true));

        var local = ConfigLoader.Load(yaml, null, Env);
        (local.CollectionsOnConvertToCapped, local.CollectionsOnUnchangeable, local.ValidatorsPrune, local.ValidatorsOnInvalidDocuments, local.ValidatorsCountInvalidDocuments)
            .ShouldBe(("allow", "skip", "remove", "fail", true));

        var prod = ConfigLoader.Load(yaml, "prod", Env);
        (prod.CollectionsOnConvertToCapped, prod.CollectionsOnUnchangeable, prod.ValidatorsPrune, prod.ValidatorsOnInvalidDocuments, prod.ValidatorsCountInvalidDocuments)
            .ShouldBe(("allow", "skip", "remove", "fail", false));
    }

    [Fact]
    public void Undeclared_collections_are_left_alone_by_default_and_prune_and_ignore_can_be_set()
    {
        var defaults = ConfigLoader.Load(Yaml, null, Env);
        (defaults.CollectionsPrune, defaults.CollectionsIgnore.Count).ShouldBe(("off", 0));

        var config = ConfigLoader.Load(Yaml + """

            collections:
              prune: drop
              ignore:
                - "audit_*"
                - scratch
            """, null, Env);
        config.CollectionsPrune.ShouldBe("drop");
        config.CollectionsIgnore.ShouldBe(["audit_*", "scratch"]);

        ConfigLoader.Load(Yaml + "\ncollections:\n  prune: report\n  ignore: tmp_*\n", null, Env).CollectionsIgnore.ShouldBe(["tmp_*"]);
    }

    [Fact]
    public void Search_index_settings_default_to_report_no_wait_300s_and_can_be_changed_per_environment()
    {
        var yaml = Yaml + """

            searchIndexes:
              prune: drop
              waitForReady: true
              waitTimeout: 600
            """;
        yaml = yaml.Replace("lockWaitTimeout: 5", "lockWaitTimeout: 5\n    searchIndexes:\n      waitTimeout: 900", StringComparison.Ordinal);

        var defaults = ConfigLoader.Load(Yaml, null, Env);
        (defaults.SearchIndexesPrune, defaults.SearchIndexesWaitForReady, defaults.SearchIndexesWaitTimeoutSeconds)
            .ShouldBe(("report", false, 300));

        var local = ConfigLoader.Load(yaml, null, Env);
        (local.SearchIndexesPrune, local.SearchIndexesWaitForReady, local.SearchIndexesWaitTimeoutSeconds).ShouldBe(("drop", true, 600));

        var prod = ConfigLoader.Load(yaml, "prod", Env);
        (prod.SearchIndexesPrune, prod.SearchIndexesWaitForReady, prod.SearchIndexesWaitTimeoutSeconds).ShouldBe(("drop", true, 900));
    }

    [Theory]
    [InlineData("dropHiddenAfter")]
    [InlineData("supersededWindow")]
    public void Index_durations_must_not_be_negative(string setting)
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://x", DatabaseName = "db" };
        if (setting == "dropHiddenAfter")
        {
            config.IndexesDropHiddenAfterSeconds = -1;
        }
        else
        {
            config.IndexesSupersededWindowSeconds = -1;
        }

        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(config)).Message.ShouldBe($"'indexes.{setting}' must not be negative.");
    }

    [Fact]
    public void Search_index_wait_timeout_must_not_be_negative()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://x", DatabaseName = "db", SearchIndexesWaitTimeoutSeconds = -1 };

        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(config))
            .Message.ShouldBe("'searchIndexes.waitTimeout' must not be negative.");
    }

    [Fact]
    public void Every_setting_problem_is_reported_together()
    {
        var config = new ResolvedConfig
        {
            MongoUrl = "mongodb://x",
            DatabaseName = "db",
            StateCollection = " ",
            LockTtlSeconds = 2,
            LockWaitTimeoutSeconds = -1,
            TransactionRetryTimeoutSeconds = -1,
        };

        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(config)).Message.ShouldBe(
            "'stateCollection' is not set in the config file. 'lockTtl' must be at least 3 seconds. " +
            "'lockWaitTimeout' must not be negative. 'transactionRetryTimeout' must not be negative.");
    }

    [Fact]
    public void A_tunnel_without_a_way_to_sign_in_names_the_settings_that_give_one()
    {
        Should.Throw<ConfigException>(() => ConfigLoader.Load("tunnel:\n  host: h\n  user: u", null, Env)).Message.ShouldBe(
            "'tunnel' needs one of 'tunnel.password', 'tunnel.privateKey' or 'tunnel.privateKeyPath'.");
    }

    [Fact]
    public void Results_max_bytes_must_be_positive()
    {
        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(new ResolvedConfig { MongoUrl = "mongodb://x", DatabaseName = "db", ResultsMaxBytes = 0 }))
            .Message.ShouldBe("'results.maxBytes' must be positive.");
    }

    [Fact]
    public void Ensure_connectable_requires_url_and_database()
    {
        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(new ResolvedConfig { DatabaseName = "db" }));
        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(new ResolvedConfig { MongoUrl = "mongodb://x" }));
        Should.NotThrow(() => ConfigLoader.EnsureConnectable(new ResolvedConfig { MongoUrl = "mongodb://x", DatabaseName = "db" }));
        Should.Throw<ConfigException>(() => ConfigLoader.EnsureConnectable(new ResolvedConfig { MongoUrl = "mongodb://x", DatabaseName = "db", TransactionRetryTimeoutSeconds = -1 }))
            .Message.ShouldContain("transactionRetryTimeout");
    }

    [Fact]
    public void Project_is_resolved_relative_to_the_config_file()
    {
        var directory = Directory.CreateTempSubdirectory("mm-config-");
        try
        {
            var path = Path.Combine(directory.FullName, "migrate-mongo.yaml");
            File.WriteAllText(path, "project: src/Migrations\n");

            ConfigLoader.LoadFile(path, null, Env).Project.ShouldBe(Path.Combine(directory.FullName, "src", "Migrations"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("project: db\nscripts: scripts\n", null)]
    [InlineData("project: db\nenvironments:\n  prod:\n    scripts: scripts\n", "prod")]
    public void Project_and_scripts_cant_both_be_set(string yaml, string? environment)
    {
        foreach (var projectOnly in new[] { false, true })
        {
            Should.Throw<ConfigException>(() => ConfigLoader.Load(yaml, environment, Env, projectOnly)).Message
                .ShouldBe("Set either 'project' (C# migrations) or 'scripts' (JavaScript or TypeScript migrations), not both.");
        }
    }

    [Fact]
    public void Scripts_are_resolved_relative_to_the_config_file_even_when_only_loading_the_project()
    {
        var directory = Directory.CreateTempSubdirectory("mm-config-");
        try
        {
            var path = Path.Combine(directory.FullName, "migrate-mongo.yaml");
            File.WriteAllText(path, "scripts: db/scripts\n");

            ConfigLoader.LoadFile(path, null, Env).Scripts.ShouldBe(Path.Combine(directory.FullName, "db", "scripts"));
            var projectOnly = ConfigLoader.LoadFile(path, null, Env, projectOnly: true);
            projectOnly.Scripts.ShouldBe(Path.Combine(directory.FullName, "db", "scripts"));
            projectOnly.Project.ShouldBeNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Migration_template_is_resolved_relative_to_the_config_file_even_when_only_loading_the_project()
    {
        var directory = Directory.CreateTempSubdirectory("mm-config-");
        try
        {
            var path = Path.Combine(directory.FullName, "migrate-mongo.yaml");
            File.WriteAllText(path, "project: src/Migrations\nmigrationTemplate: templates/migration.cs.template\n");

            ConfigLoader.LoadFile(path, null, Env, projectOnly: true).MigrationTemplate
                .ShouldBe(Path.Combine(directory.FullName, "templates", "migration.cs.template"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
