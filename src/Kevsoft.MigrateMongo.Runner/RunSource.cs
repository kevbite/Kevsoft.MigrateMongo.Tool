using System.Reflection;
using Kevsoft.MigrateMongo.Config;

namespace Kevsoft.MigrateMongo.Runner;

/// <summary>Where a run's migrations and collection definitions come from, and what to say when there are none.</summary>
/// <param name="Source">Loaded once the config has passed its checks, before connecting.</param>
/// <param name="NothingFoundMessage">The warning for a source with no migrations or collection definitions.</param>
internal sealed record RunSource(IMigrationSource Source, string NothingFoundMessage);

/// <summary>
/// Chooses a run's <see cref="RunSource"/> from its config, once per run. A C# runner uses
/// <see cref="CompiledRunSourceResolver"/>; the migrate-mongo tool, running a scripts project as its own runner, sets
/// <see cref="MigrateMongoRunnerOptions.SourceResolver"/> to one that loads the scripts.
/// </summary>
internal interface IRunSourceResolver
{
    /// <exception cref="ConfigException">This runner can't run the config.</exception>
    RunSource Resolve(ResolvedConfig config);
}

/// <summary>A C# runner's source: its source-generated migrations. It refuses a scripts project.</summary>
internal sealed class CompiledRunSourceResolver(MigrateMongoRunnerOptions options, Assembly? entryAssembly) : IRunSourceResolver
{
    public RunSource Resolve(ResolvedConfig config)
    {
        if (config.Scripts is not null)
        {
            throw new ConfigException(
                "The config sets 'scripts', which a C# runner can't run; run it with the migrate-mongo tool, or remove 'scripts' for a C# project.");
        }

        // Silence about an empty source would hide a build that skipped the source generator: `up` would report nothing to do.
        return new RunSource(
            new CompiledMigrationSource(options, entryAssembly),
            "No migrations or collection definitions were found. If you expected some, check the build output for warning " +
            "CS9057 (the compiler is too old for the Kevsoft.MigrateMongo source generator), or add the assembly that " +
            "contains them to MigrateMongoRunnerOptions.Assemblies.");
    }
}
