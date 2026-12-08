using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Hosting;
using Kevsoft.MigrateMongo.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Hosting;

public sealed class HostingTests
{
    [Fact]
    public void AddMongoMigrations_registers_a_runner_without_running_on_startup()
    {
        var services = new ServiceCollection();

        services.AddMongoMigrations(o => o.DatabaseName = "app");

        using var provider = services.BuildServiceProvider();
        provider.GetService<IMongoMigrationRunner>().ShouldNotBeNull();
        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }

    [Fact]
    public void RunOnStartup_registers_one_startup_service_even_when_called_repeatedly()
    {
        var services = new ServiceCollection();

        services.AddMongoMigrations(o => o.DatabaseName = "app").RunOnStartup().RunOnStartup();
        services.AddMongoMigrations(o => o.LockTtl = TimeSpan.FromMinutes(1)).RunOnStartup();

        using var provider = services.BuildServiceProvider();
        provider.GetServices<IHostedService>().ShouldHaveSingleItem().ShouldBeOfType<MongoMigrationStartupService>();
        services.Count(d => d.ServiceType == typeof(IMongoMigrationRunner)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(IValidateOptions<MongoMigrationOptions>)).ShouldBe(1);
    }

    [Fact]
    public void Configure_delegates_are_applied_in_order_and_can_use_services()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AppSettings("from-services"));

        var builder = services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "first";
            o.StateCollection = "_changes";
        });
        services.AddMongoMigrations((sp, o) => o.DatabaseName = sp.GetRequiredService<AppSettings>().DatabaseName);

        using var provider = services.BuildServiceProvider();
        var options = builder.Registration.CreateOptions(provider);
        options.DatabaseName.ShouldBe("from-services");
        options.StateCollection.ShouldBe("_changes");
        options.LockTtl.ShouldBe(TimeSpan.FromMinutes(5));
        options.LockWaitTimeout.ShouldBe(TimeSpan.FromMinutes(1));
        options.TransactionRetryTimeout.ShouldBe(TimeSpan.FromSeconds(120));
        options.OnChecksumMismatch.ShouldBe(ChecksumMismatchBehavior.Fail);
        options.Transaction.ShouldBe(TransactionMode.Auto);
    }

    [Fact]
    public void Named_migrations_can_configure_distinct_databases_and_runners()
    {
        var services = new ServiceCollection();
        var first = services.AddMongoMigrations("catalog", o => o.DatabaseName = "catalog-db");
        var second = services.AddMongoMigrations("identity", o => o.DatabaseName = "identity-db");
        first.AddSource(new EmptySource());
        second.AddSource(new EmptySource());

        using var provider = services.BuildServiceProvider();

        first.Registration.CreateOptions(provider).DatabaseName.ShouldBe("catalog-db");
        second.Registration.CreateOptions(provider).DatabaseName.ShouldBe("identity-db");
        provider.GetRequiredKeyedService<IMongoMigrationRunner>("catalog").ShouldNotBeNull();
        provider.GetRequiredKeyedService<IMongoMigrationRunner>("identity").ShouldNotBeNull();
    }

    [Fact]
    public void Service_provider_options_work_without_the_action_only_overload()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AppSettings("configured-from-service"));
        var builder = services.AddMongoMigrations((provider, options) =>
            options.DatabaseName = provider.GetRequiredService<AppSettings>().DatabaseName);

        using var provider = services.BuildServiceProvider();

        builder.Registration.CreateOptions(provider).DatabaseName.ShouldBe("configured-from-service");
    }

    [Fact]
    public async Task Options_are_validated_at_host_start_without_running_migrations()
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(_ => { });
        using var provider = services.BuildServiceProvider();

        var error = await Should.ThrowAsync<OptionsValidationException>(() => ValidateOnStartAsync(provider));

        error.Message.ShouldBe("MongoMigrationOptions.DatabaseName is required.");
    }

    [Fact]
    public async Task Options_set_from_services_are_validated_at_host_start()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AppSettings("app"));
        services.AddMongoMigrations((sp, o) =>
        {
            o.DatabaseName = sp.GetRequiredService<AppSettings>().DatabaseName;
            o.LockTtl = TimeSpan.FromSeconds(1);
        });
        using var provider = services.BuildServiceProvider();

        var error = await Should.ThrowAsync<OptionsValidationException>(() => ValidateOnStartAsync(provider));

        error.Message.ShouldBe("MongoMigrationOptions.LockTtl must be at least 3 seconds.");
    }

    [Fact]
    public async Task Named_options_are_validated_at_host_start_with_their_name()
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(o => o.DatabaseName = "app");
        services.AddMongoMigrations("catalog", o => o.LockWaitTimeout = TimeSpan.FromSeconds(-1));
        using var provider = services.BuildServiceProvider();

        var error = await Should.ThrowAsync<OptionsValidationException>(() => ValidateOnStartAsync(provider));

        error.OptionsName.ShouldBe("catalog");
        error.Message.ShouldBe("Migrations 'catalog': MongoMigrationOptions.DatabaseName is required.; " +
                               "Migrations 'catalog': MongoMigrationOptions.LockWaitTimeout must not be negative.");
    }

    [Fact]
    public async Task Missing_database_name_is_reported()
    {
        var runner = Runner(services => services.AddMongoMigrations(_ => { }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Message.ShouldBe("MongoMigrationOptions.DatabaseName is required.");
    }

    [Fact]
    public async Task Invalid_timeouts_are_reported_together()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.LockTtl = TimeSpan.FromSeconds(2.5);
            o.LockWaitTimeout = TimeSpan.FromSeconds(-1);
            o.TransactionRetryTimeout = TimeSpan.FromSeconds(-1);
            o.ResultsMaxBytes = 0;
            o.DropHiddenIndexesAfter = TimeSpan.FromSeconds(-1);
            o.SupersededDefinitionWindow = TimeSpan.FromSeconds(-1);
            o.SearchIndexWaitTimeout = TimeSpan.FromSeconds(-1);
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Failures.ShouldBe([
            "MongoMigrationOptions.LockTtl must be at least 3 seconds.",
            "MongoMigrationOptions.LockWaitTimeout must not be negative.",
            "MongoMigrationOptions.TransactionRetryTimeout must not be negative.",
            "MongoMigrationOptions.ResultsMaxBytes must be positive.",
            "MongoMigrationOptions.DropHiddenIndexesAfter must not be negative.",
            "MongoMigrationOptions.SupersededDefinitionWindow must not be negative.",
            "MongoMigrationOptions.SearchIndexWaitTimeout must not be negative.",
        ]);
    }

    [Fact]
    public async Task The_shortest_lock_ttl_the_cli_accepts_is_accepted()
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.LockTtl = TimeSpan.FromSeconds(3);
        });
        using var provider = services.BuildServiceProvider();

        await ValidateOnStartAsync(provider);
    }

    [Fact]
    public async Task Tunnel_settings_follow_the_same_rules_as_the_config_file()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://db.internal:27017";
            o.Tunnel = new TunnelConfig { Port = 0, PrivateKey = "key", PrivateKeyPath = "id_ed25519", HostKeyFingerprint = "MD5:aa", Mode = "magic" };
            o.TunnelProvider = new UnusedTunnelProvider();
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Failures.ShouldBe([
            "MongoMigrationOptions.Tunnel.Host is required.",
            "MongoMigrationOptions.Tunnel.User is required.",
            "MongoMigrationOptions.Tunnel.Port must be between 1 and 65535.",
            "MongoMigrationOptions.Tunnel can't have both MongoMigrationOptions.Tunnel.PrivateKey and MongoMigrationOptions.Tunnel.PrivateKeyPath.",
            "MongoMigrationOptions.Tunnel.HostKeyFingerprint must be a SHA256 fingerprint as printed by 'ssh-keygen -lf', e.g. 'SHA256:abc...'.",
            "MongoMigrationOptions.Tunnel.Mode must be 'socks' or 'local' but was 'magic'.",
        ]);
    }

    [Fact]
    public async Task A_tunnel_needs_a_way_to_sign_in()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://db.internal:27017";
            o.Tunnel = new TunnelConfig { Host = "bastion", User = "u" };
            o.TunnelProvider = new UnusedTunnelProvider();
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Message.ShouldBe("MongoMigrationOptions.Tunnel needs one of MongoMigrationOptions.Tunnel.Password, MongoMigrationOptions.Tunnel.PrivateKey or MongoMigrationOptions.Tunnel.PrivateKeyPath.");
    }

    [Fact]
    public async Task An_srv_connection_string_is_accepted_without_being_looked_up()
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb+srv://cluster0.example.invalid/?retryWrites=true";
        });
        using var provider = services.BuildServiceProvider();

        await ValidateOnStartAsync(provider);
    }

    [Theory]
    [InlineData(2, 0, "Invalid migration configuration: indexes.onRebuild must be allow or fail.")]
    [InlineData(0, -1, "Invalid migration configuration: validators.onInvalidDocuments must be warn or fail.")]
    [InlineData(2, 2, "Invalid migration configuration: indexes.onRebuild must be allow or fail. validators.onInvalidDocuments must be warn or fail.")]
    public async Task Invalid_collection_policies_return_failure_before_connecting(int rebuild, int invalidDocuments, string message)
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.IndexRebuild = (IndexRebuild)rebuild;
            o.OnInvalidDocuments = (InvalidDocuments)invalidDocuments;
        }).AddSource(new EmptySource()));

        var result = await runner.UpAsync(cancellationToken: TestContext.Current.CancellationToken);

        result.ExitCode.ShouldBe(1);
        result.Message.ShouldBe(message);
    }

    [Fact]
    public async Task Invalid_collection_policy_stops_startup_with_the_failure_result()
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.IndexRebuild = (IndexRebuild)2;
        }).AddSource(new EmptySource()).RunOnStartup();
        using var provider = services.BuildServiceProvider();
        var service = provider.GetServices<IHostedService>().OfType<MongoMigrationStartupService>().Single();

        var error = await Should.ThrowAsync<MongoMigrationException>(() => service.StartingAsync(TestContext.Current.CancellationToken));

        error.Result.ExitCode.ShouldBe(1);
        error.Result.Message.ShouldBe("Invalid migration configuration: indexes.onRebuild must be allow or fail.");
    }

    [Fact]
    public async Task A_tunnel_needs_a_connection_string_and_a_provider()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.Tunnel = new Kevsoft.MigrateMongo.Config.TunnelConfig { Host = "bastion", User = "u", Password = "p" };
        }));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Failures.ShouldBe([
            "MongoMigrationOptions.Tunnel needs MongoMigrationOptions.ConnectionString; a registered IMongoClient can't be tunnelled.",
            "MongoMigrationOptions.Tunnel needs a MongoMigrationOptions.TunnelProvider: add the Kevsoft.MigrateMongo.Tunnel package and set `TunnelProvider = new SshTunnelProvider()`.",
        ]);
    }

    [Fact]
    public async Task Not_choosing_any_migrations_is_reported()
    {
        var runner = Runner(services => services.AddMongoMigrations(o => o.DatabaseName = "app"));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => runner.UpAsync());

        error.Message.ShouldBe("No migrations have been configured. Call FromAssemblyContaining<T>() (or FromAssembly/AddSource) after AddMongoMigrations(...).");
    }

    [Fact]
    public async Task No_connection_string_and_no_registered_client_is_reported()
    {
        var runner = Runner(services => services.AddMongoMigrations(o => o.DatabaseName = "app").AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => runner.UpAsync());

        error.Message.ShouldBe("Set MongoMigrationOptions.ConnectionString or register an IMongoClient in the service collection.");
    }

    [Fact]
    public async Task Invalid_connection_string_error_does_not_include_credentials()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://deploy:sensitive-password/path@db.internal:27017";
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Message.ShouldBe("MongoMigrationOptions.ConnectionString is not a valid MongoDB connection string.");
        error.Message.ShouldNotContain("sensitive-password");
    }

    [Fact]
    public async Task A_connection_string_a_tunnel_breaks_is_reported_without_its_password()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://deploy:sensitive-password@db.internal:27017";
            o.Tunnel = new TunnelConfig { Host = "bastion", User = "user", Password = "p", Mode = TunnelConfig.LocalMode };
            o.TunnelProvider = new BrokenTunnelProvider();
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<ConfigException>(() => runner.UpAsync());

        error.Message.ShouldStartWith("MongoMigrationOptions.ConnectionString is not a valid MongoDB connection string through the tunnel (mongodb://<redacted>@127.0.0.1:notaport/): ");
        error.Message.ShouldNotContain("sensitive-password");
    }

    [Fact]
    public async Task A_connection_string_a_tunnel_breaks_is_reported_without_a_driver_reason_holding_a_secret()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://db.internal:27017";
            o.Tunnel = new TunnelConfig { Host = "bastion", User = "user", Password = "p", Mode = TunnelConfig.LocalMode };
            o.TunnelProvider = new BrokenTunnelProvider(
                "mongodb://127.0.0.1:27017/?authMechanism=MONGODB-AWS&authMechanismProperties=AWS_SESSION_TOKEN:s3cr3t-t0ken,broken");
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<ConfigException>(() => runner.UpAsync());

        // Driver 3.9.0 quotes the whole authMechanismProperties value in its reason, so that's left out; later drivers
        // don't, and their reason is kept. Either way the token never shows.
        error.Message.ShouldStartWith(
            "MongoMigrationOptions.ConnectionString is not a valid MongoDB connection string through the tunnel " +
            "(mongodb://127.0.0.1:27017/?authMechanism=MONGODB-AWS&authMechanismProperties=AWS_SESSION_TOKEN:<redacted>,broken)");
        error.Message.ShouldNotContain("s3cr3t-t0ken");
    }

    [Fact]
    public async Task An_invalid_connection_string_is_reported_before_a_tunnel_opens()
    {
        var runner = Runner(services => services.AddMongoMigrations(o =>
        {
            o.DatabaseName = "app";
            o.ConnectionString = "mongodb://deploy:sensitive-password/path@db.internal:27017";
            o.Tunnel = new TunnelConfig { Host = "bastion", User = "user", Password = "p", Mode = TunnelConfig.LocalMode };
            o.TunnelProvider = new UnusedTunnelProvider();
        }).AddSource(new EmptySource()));

        var error = await Should.ThrowAsync<OptionsValidationException>(() => runner.UpAsync());

        error.Message.ShouldBe("MongoMigrationOptions.ConnectionString is not a valid MongoDB connection string.");
        error.Message.ShouldNotContain("sensitive-password");
        error.Message.ShouldNotContain("deploy");
    }

    [Fact]
    public async Task An_assembly_without_migrations_logs_a_warning()
    {
        var services = new ServiceCollection();
        var builder = services.AddMongoMigrations(o => o.DatabaseName = "app").FromAssemblyContaining<HostingTests>();
        var logger = new RecordingLogger();

        (await builder.Registration.DiscoverAsync(logger, TestContext.Current.CancellationToken)).Migrations.ShouldBeEmpty();

        logger.Entries.ShouldBe([(LogLevel.Warning, "Assembly Kevsoft.MigrateMongo.Tests doesn't contain any migrations.")]);
    }

    [Fact]
    public async Task Startup_service_applies_migrations_before_the_host_starts()
    {
        var runner = new FakeRunner(new CommandResult { ExitCode = 0 });
        var service = StartupService(runner);

        await service.StartingAsync(CancellationToken.None);

        runner.UpCalls.ShouldBe(1);
        runner.UpArguments!.Only.ShouldBeNull();
    }

    [Fact]
    public async Task Startup_service_can_leave_collection_definitions_to_a_deploy_step()
    {
        var runner = new FakeRunner(new CommandResult { ExitCode = 0 });
        var service = StartupService(runner, o => o.Collections = false);

        await service.StartingAsync(CancellationToken.None);

        runner.UpArguments!.Only.ShouldBe("migrations");
    }

    [Fact]
    public async Task Startup_service_passes_allowances_for_refused_collection_changes()
    {
        var runner = new FakeRunner(new CommandResult { ExitCode = 0 });
        var service = StartupService(runner, o =>
        {
            o.AllowRebuild = ["orders.reference_1"];
            o.AllowUnmatched = ["customers"];
            o.AllowSuperseded = true;
        });

        await service.StartingAsync(CancellationToken.None);

        var arguments = runner.UpArguments!;
        arguments.AllowRebuild.ShouldBe(["orders.reference_1"]);
        arguments.AllowUnmatched.ShouldBe(["customers"]);
        arguments.AllowSuperseded.ShouldBeTrue();
    }

    [Fact]
    public async Task Startup_service_stops_the_host_when_migrations_fail()
    {
        var result = new CommandResult { ExitCode = 3, Message = "Timed out waiting for the lock." };
        var service = StartupService(new FakeRunner(result));

        var error = await Should.ThrowAsync<MongoMigrationException>(() => service.StartingAsync(CancellationToken.None));

        error.Message.ShouldBe("Timed out waiting for the lock.");
        error.Result.ShouldBeSameAs(result);
    }

    [Fact]
    public async Task Startup_failure_without_a_message_reports_the_exit_code()
    {
        var service = StartupService(new FakeRunner(new CommandResult { ExitCode = 1 }));

        var error = await Should.ThrowAsync<MongoMigrationException>(() => service.StartingAsync(CancellationToken.None));

        error.Message.ShouldBe("Migrations failed with exit code 1.");
    }

    [Fact]
    public void Engine_events_are_written_to_the_application_log()
    {
        var logger = new RecordingLogger();
        var sink = new LoggerEventSink(logger);

        sink.OnEvent(new RunnerEvent { Type = EventTypes.LockWaiting, Message = "Waiting for lock held by run abc." });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.LockAcquired, Message = "Acquired lock (run def)." });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.MigrationStarted, MigrationId = "20260101000001", Name = "create-users", Direction = "up" });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.Log, Level = "warning", Message = "careful" });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.MigrationCompleted, MigrationId = "20260101000001", Name = "create-users", Direction = "up", DurationMs = 12 });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.MigrationStarted, MigrationId = "20260101000002", Name = "seed", Direction = "down" });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.MigrationCompleted, MigrationId = "20260101000002", Name = "seed", Direction = "down", DurationMs = 5 });
        var duplicateKey = new InvalidOperationException("E11000 duplicate key");
        sink.OnEvent(new RunnerEvent { Type = EventTypes.MigrationFailed, MigrationId = "20260101000003", Name = "broken", Direction = "up", Error = "E11000 duplicate key", Exception = duplicateKey });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = 0, Message = "Applied 1 migration." } });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = 1, Message = "1 migration failed." } });

        logger.Entries.ShouldBe([
            (LogLevel.Information, "Waiting for lock held by run abc."),
            (LogLevel.Debug, "Acquired lock (run def)."),
            (LogLevel.Information, "Applying migration 20260101000001 create-users"),
            (LogLevel.Warning, "careful"),
            (LogLevel.Information, "Applied migration 20260101000001 create-users in 12ms"),
            (LogLevel.Information, "Rolling back migration 20260101000002 seed"),
            (LogLevel.Information, "Rolled back migration 20260101000002 seed in 5ms"),
            (LogLevel.Error, "Migration 20260101000003 broken failed: E11000 duplicate key"),
            (LogLevel.Information, "Applied 1 migration."),
            (LogLevel.Error, "Migrations failed (exit code 1): 1 migration failed."),
        ]);
        logger.Exceptions[7].ShouldBeSameAs(duplicateKey);
    }

    [Fact]
    public void Results_are_logged_with_their_issues()
    {
        var logger = new RecordingLogger();
        var sink = new LoggerEventSink(logger);
        const string Modified = "20260101000001 first was modified after being applied.";

        sink.OnEvent(new RunnerEvent
        {
            Type = EventTypes.Result,
            Result = new CommandResult
            {
                ExitCode = ExitCodes.Success,
                Message = "Applied 1 migration(s) in batch 2.",
                Issues = [new ValidationIssue { Severity = "warning", Kind = "checksumMismatch", Message = Modified }],
            },
        });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = ExitCodes.PendingMigrations, Message = "Would apply 1 migration(s) as batch 3." } });
        // Errors that stopped the run are already in its message.
        sink.OnEvent(new RunnerEvent
        {
            Type = EventTypes.Result,
            Result = new CommandResult
            {
                ExitCode = ExitCodes.ValidationFailed,
                Message = Modified,
                Issues = [new ValidationIssue { Severity = "error", Kind = "checksumMismatch", Message = Modified }],
            },
        });

        logger.Entries.ShouldBe([
            (LogLevel.Warning, Modified),
            (LogLevel.Information, "Applied 1 migration(s) in batch 2."),
            (LogLevel.Information, "Would apply 1 migration(s) as batch 3."),
            (LogLevel.Error, $"Migrations failed (exit code 4): {Modified}"),
        ]);
    }

    [Fact]
    public void Collection_events_are_written_to_the_application_log()
    {
        var logger = new RecordingLogger();
        var sink = new LoggerEventSink(logger);

        sink.OnEvent(new RunnerEvent { Type = EventTypes.CollectionStarted, Collection = "cases" });
        sink.OnEvent(new RunnerEvent
        {
            Type = EventTypes.CollectionCompleted,
            Collection = "cases",
            DurationMs = 40,
            Changes = [new IndexChangeInfo { Action = "create", Index = "status_1" }, new IndexChangeInfo { Action = "hide", Index = "old_1" }],
        });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.CollectionCompleted, Collection = "users", Changes = [] });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.CollectionSkipped, Collection = "orders", Message = "orders: superseded." });
        sink.OnEvent(new RunnerEvent { Type = EventTypes.CollectionFailed, Collection = "events", Error = "rebuild blocked" });

        logger.Entries.ShouldBe([
            (LogLevel.Information, "Changing collection cases's indexes"),
            (LogLevel.Information, "Made 2 change(s) to collection cases's indexes in 40ms"),
            (LogLevel.Debug, "Collection users's indexes match its definition"),
            (LogLevel.Warning, "orders: superseded."),
            (LogLevel.Error, "Collection events failed: rebuild blocked"),
        ]);
    }

    // What the host does before it starts anything: .NET 11 runs startup validation asynchronously.
    private static async Task ValidateOnStartAsync(IServiceProvider provider)
    {
#if NET11_0_OR_GREATER
        await provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken);
#else
        provider.GetRequiredService<IStartupValidator>().Validate();
        await Task.CompletedTask;
#endif
    }

    private static IMongoMigrationRunner Runner(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider().GetRequiredService<IMongoMigrationRunner>();
    }

    private static MongoMigrationStartupService StartupService(IMongoMigrationRunner runner, Action<MongoMigrationStartupOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddMongoMigrations(o => o.DatabaseName = "app").RunOnStartup(configure);
        services.AddSingleton(runner);
        return services.BuildServiceProvider().GetServices<IHostedService>().OfType<MongoMigrationStartupService>().Single();
    }

    private sealed record AppSettings(string DatabaseName);

    private sealed class EmptySource : IMigrationSource
    {
        public ValueTask<MigrationSourceContents> LoadAsync(CancellationToken cancellationToken) => new(MigrationSourceContents.Empty);
    }

    /// <summary>A tunnel whose connection string the driver can't parse.</summary>
    private sealed class BrokenTunnelProvider(string brokenUrl = "mongodb://deploy:sensitive-password@127.0.0.1:notaport/") : IMongoTunnelProvider
    {
        public Task<IMongoTunnel> OpenAsync(TunnelConfig config, string mongoUrl, MongoTunnelOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<IMongoTunnel>(new BrokenTunnel(brokenUrl));

        private sealed class BrokenTunnel(string brokenUrl) : IMongoTunnel
        {
            public string MongoUrl => brokenUrl;

            public string Description => "broken";

            public void Dispose()
            {
            }
        }
    }

    private sealed class UnusedTunnelProvider : IMongoTunnelProvider
    {
        public Task<IMongoTunnel> OpenAsync(TunnelConfig config, string mongoUrl, MongoTunnelOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Options validation should have stopped the run before the tunnel opened.");
    }

    private sealed class FakeRunner(CommandResult result) : IMongoMigrationRunner
    {
        public int UpCalls { get; private set; }

        public Task<CommandResult> UpAsync(string? to = null, CancellationToken cancellationToken = default)
        {
            UpCalls++;
            return Task.FromResult(result);
        }

        public Task<CommandResult> DryRunUpAsync(string? to = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CommandResult> StatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CommandResult> PlanAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CommandResult> ValidateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CommandResult> ShowAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public CommandArguments? UpArguments { get; private set; }

        public Task<CommandResult> ExecuteAsync(string command, CommandArguments arguments, CancellationToken cancellationToken = default)
        {
            if (command != "up")
            {
                throw new NotSupportedException();
            }

            UpArguments = arguments;
            return UpAsync(arguments.To, cancellationToken);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        /// <summary>The exception logged with each entry in <see cref="Entries"/>.</summary>
        public List<Exception?> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
            Exceptions.Add(exception);
        }
    }
}
