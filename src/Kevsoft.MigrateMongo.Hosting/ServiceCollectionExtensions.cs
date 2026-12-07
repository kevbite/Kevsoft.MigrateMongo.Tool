using System.Reflection;
using Kevsoft.MigrateMongo.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kevsoft.MigrateMongo.Hosting
{
    /// <summary>Configures where migrations come from and whether they run on startup.</summary>
    public sealed class MongoMigrationsBuilder
    {
        internal MongoMigrationsBuilder(Microsoft.Extensions.DependencyInjection.IServiceCollection services, MongoMigrationRegistration registration)
        {
            Services = services;
            Registration = registration;
        }

        /// <summary>The service collection the migrations are registered in.</summary>
        public Microsoft.Extensions.DependencyInjection.IServiceCollection Services { get; }

        internal MongoMigrationRegistration Registration { get; }

        /// <summary>Runs the source-generated migrations in <paramref name="assembly"/>.</summary>
        public MongoMigrationsBuilder FromAssembly(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            if (!Registration.Assemblies.Contains(assembly))
            {
                Registration.Assemblies.Add(assembly);
            }

            return this;
        }

        /// <summary>Runs the source-generated migrations in the assembly that contains <typeparamref name="T"/>.</summary>
        public MongoMigrationsBuilder FromAssemblyContaining<T>() => FromAssembly(typeof(T).Assembly);

        /// <summary>Adds a custom migration source.</summary>
        public MongoMigrationsBuilder AddSource(IMigrationSource source)
        {
            ArgumentNullException.ThrowIfNull(source);
            Registration.Sources.Add(source);
            return this;
        }

        /// <summary>
        /// Applies pending migrations, then brings collections in line with their definitions, when the host starts: before any
        /// other hosted service (including the ASP.NET Core server) starts. If a migration or a collection change fails, or
        /// the lock can't be acquired in time, the host fails to start.
        /// </summary>
        /// <param name="configure">
        /// Set <see cref="MongoMigrationStartupOptions.Collections"/> to false to leave collection definitions to a deploy step,
        /// so long index builds and blocked changes don't hold up or stop startup.
        /// </param>
        public MongoMigrationsBuilder RunOnStartup(Action<MongoMigrationStartupOptions>? configure = null)
        {
            configure?.Invoke(Registration.Startup);
            if (!Registration.StartupServiceAdded)
            {
                if (Registration.OptionsName.Length == 0)
                {
                    Services.TryAddEnumerable(Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<IHostedService, MongoMigrationStartupService>());
                }
                else
                {
                    Services.AddSingleton<IHostedService>(services =>
                        new MongoMigrationStartupService(
                            services.GetRequiredKeyedService<IMongoMigrationRunner>(Registration.OptionsName),
                            Registration));
                }

                Registration.StartupServiceAdded = true;
            }

            return this;
        }
    }

    /// <summary>
    /// What <see cref="MongoMigrationsBuilder.RunOnStartup"/> applies. The <c>Allow…</c> options are the CLI's <c>--allow-…</c>
    /// options, for getting one deploy past a change that's refused; remove them once it has run.
    /// </summary>
    public sealed class MongoMigrationStartupOptions
    {
        /// <summary>Also bring collections in line with their <c>[ManagedCollection]</c> definitions (default true).</summary>
        public bool Collections { get; set; } = true;

        /// <summary>
        /// Rebuilds to allow although <see cref="IndexRebuild.Fail"/> refuses them, as <c>collection.index</c>
        /// (<c>--allow-rebuild</c>).
        /// </summary>
        public IReadOnlyList<string> AllowRebuild { get; set; } = [];

        /// <summary>
        /// Collections whose declared indexes may use none of the fields the existing ones use (<c>--allow-unmatched</c>), e.g.
        /// when replacing every index on purpose.
        /// </summary>
        public IReadOnlyList<string> AllowUnmatched { get; set; } = [];

        /// <summary>
        /// Collections that may be converted to capped although <see cref="MongoMigrationOptions.ConvertToCapped"/> refuses it
        /// (<c>--allow-convert-to-capped</c>).
        /// </summary>
        public IReadOnlyList<string> AllowConvertToCapped { get; set; } = [];

        /// <summary>
        /// Collections whose options MongoDB can't change in place are left as they are, and the rest applied
        /// (<c>--skip-unchangeable</c>).
        /// </summary>
        public IReadOnlyList<string> SkipUnchangeable { get; set; } = [];

        /// <summary>
        /// Collections whose validator may change although existing documents fail it and
        /// <see cref="MongoMigrationOptions.OnInvalidDocuments"/> is <see cref="InvalidDocuments.Fail"/> (<c>--allow-invalid-documents</c>).
        /// </summary>
        public IReadOnlyList<string> AllowInvalidDocuments { get; set; } = [];
        /// <summary>
        /// Apply definitions a newer run replaced less than <see cref="MongoMigrationOptions.SupersededDefinitionWindow"/> ago
        /// (<c>--allow-superseded</c>), e.g. when rolling back on purpose.
        /// </summary>
        public bool AllowSuperseded { get; set; }
    }

    internal sealed class MongoMigrationRegistration
    {
        public MongoMigrationRegistration(string optionsName) => OptionsName = optionsName;

        public string OptionsName { get; }

        public bool StartupServiceAdded { get; set; }

        public List<Assembly> Assemblies { get; } = [];

        public List<IMigrationSource> Sources { get; } = [];

        public MongoMigrationStartupOptions Startup { get; } = new();

        /// <summary>
        /// The options for one run, configured afresh (so those set from scoped services are current) and validated.
        /// </summary>
        /// <exception cref="OptionsValidationException">The options break a rule.</exception>
        public MongoMigrationOptions CreateOptions(IServiceProvider services) =>
            services.GetRequiredService<IOptionsFactory<MongoMigrationOptions>>().Create(OptionsName);

        public async Task<(List<MigrationDescriptor> Migrations, List<CollectionDescriptor> Collections)> DiscoverAsync(
            ILogger logger, CancellationToken cancellationToken)
        {
            if (Assemblies.Count == 0 && Sources.Count == 0)
            {
                throw new InvalidOperationException(
                    "No migrations have been configured. Call FromAssemblyContaining<T>() (or FromAssembly/AddSource) after AddMongoMigrations(...).");
            }

            var sources = new List<IMigrationSource>();
            foreach (var assembly in Assemblies)
            {
                if (MigrationRegistry.ForAssembly(assembly) is { } source)
                {
                    sources.Add(source);
                }
                else
                {
                    Log.AssemblyHasNoMigrations(logger, assembly.GetName().Name);
                }
            }

            sources.AddRange(Sources);
            var migrations = new List<MigrationDescriptor>();
            var collections = new List<CollectionDescriptor>();
            foreach (var source in sources.Distinct())
            {
                var contents = await source.LoadAsync(cancellationToken).ConfigureAwait(false);
                migrations.AddRange(contents.Migrations);
                collections.AddRange(contents.Collections);
            }

            return (migrations, collections);
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Adds in-app migrations to a service collection.</summary>
    public static class MongoMigrationsServiceCollectionExtensions
    {
        /// <summary>
        /// Registers <see cref="IMongoMigrationRunner"/>. Chain <c>FromAssemblyContaining&lt;T&gt;()</c> to choose the migrations
        /// and <c>RunOnStartup()</c> to apply them when the host starts.
        /// </summary>
        public static MongoMigrationsBuilder AddMongoMigrations(this IServiceCollection services, Action<MongoMigrationOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddOptions<MongoMigrationOptions>();
            services.Configure(configure);
            return DefaultRegistration(services);
        }

        /// <inheritdoc cref="AddMongoMigrations(IServiceCollection, Action{MongoMigrationOptions})"/>
        public static MongoMigrationsBuilder AddMongoMigrations(this IServiceCollection services, Action<IServiceProvider, MongoMigrationOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            var builder = DefaultRegistration(services);
            ConfigureFromServices(services, builder.Registration.OptionsName, configure);
            return builder;
        }

        /// <summary>
        /// Registers a separately keyed runner, allowing multiple migration databases in one service provider.
        /// Resolve it with <c>GetRequiredKeyedService&lt;IMongoMigrationRunner&gt;(name)</c>.
        /// </summary>
        public static MongoMigrationsBuilder AddMongoMigrations(this IServiceCollection services, string name, Action<MongoMigrationOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MongoMigrationOptions>();
            services.Configure(name, configure);
            return NamedRegistration(services, name);
        }

        /// <summary>Registers a separately keyed runner with options configured from application services.</summary>
        public static MongoMigrationsBuilder AddMongoMigrations(this IServiceCollection services, string name, Action<IServiceProvider, MongoMigrationOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(configure);

            var builder = NamedRegistration(services, name);
            ConfigureFromServices(services, name, configure);
            return builder;
        }

        private static MongoMigrationsBuilder DefaultRegistration(IServiceCollection services)
        {
            services.AddOptions<MongoMigrationOptions>();
            var registration = services.FirstOrDefault(d =>
                d.ServiceType == typeof(MongoMigrationRegistration) && d.ServiceKey is null)?.ImplementationInstance as MongoMigrationRegistration;
            if (registration is null)
            {
                registration = new MongoMigrationRegistration(string.Empty);
                services.AddSingleton(registration);
                services.TryAddSingleton<IMongoMigrationRunner, MongoMigrationRunner>();
                ValidateOnStart(services, registration.OptionsName);
            }

            return new MongoMigrationsBuilder(services, registration);
        }

        private static MongoMigrationsBuilder NamedRegistration(IServiceCollection services, string name)
        {
            var registration = services.FirstOrDefault(d =>
                d.ServiceType == typeof(MongoMigrationRegistration) && Equals(d.ServiceKey, name))?.ImplementationInstance as MongoMigrationRegistration;
            if (registration is null)
            {
                registration = new MongoMigrationRegistration(name);
                services.AddKeyedSingleton(name, registration);
                services.AddKeyedSingleton<IMongoMigrationRunner>(name, (provider, key) =>
                    new MongoMigrationRunner(provider, provider.GetRequiredKeyedService<MongoMigrationRegistration>(key)));
                ValidateOnStart(services, name);
            }

            return new MongoMigrationsBuilder(services, registration);
        }

        // The host checks the options before it starts anything, so a mistake stops it even when migrations don't run on
        // startup; each run checks them again as it creates them.
        private static void ValidateOnStart(IServiceCollection services, string name)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MongoMigrationOptions>, MongoMigrationOptionsValidator>());
            services.AddOptions<MongoMigrationOptions>(name).ValidateOnStart();
        }

        // Applied with the other configuration, in the order it was added, so validation sees the result. A scope each
        // time, so the options can come from scoped services.
        private static void ConfigureFromServices(IServiceCollection services, string name, Action<IServiceProvider, MongoMigrationOptions> configure) =>
            services.AddSingleton<IConfigureOptions<MongoMigrationOptions>>(provider => new ConfigureNamedOptions<MongoMigrationOptions>(name, options =>
            {
                using var scope = provider.CreateScope();
                configure(scope.ServiceProvider, options);
            }));
    }
}
