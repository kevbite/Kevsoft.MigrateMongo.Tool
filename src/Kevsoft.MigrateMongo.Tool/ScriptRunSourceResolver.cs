using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Runner;
using Kevsoft.MigrateMongo.Scripting;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// The source when the tool runs a scripts project as its own runner: the scripts folder's migrations and collection
/// definitions, and nothing compiled.
/// </summary>
internal sealed class ScriptRunSourceResolver : IRunSourceResolver
{
    public RunSource Resolve(ResolvedConfig config)
    {
        var scripts = config.Scripts ?? throw new ConfigException(
            "The config doesn't set 'scripts'. The migrate-mongo tool only runs JavaScript and TypeScript projects itself; " +
            "it builds and starts a C# project's own runner.");
        if (config.Project is not null)
        {
            throw new ConfigException("Set either 'project' (C# migrations) or 'scripts' (JavaScript or TypeScript migrations), not both.");
        }

        return new RunSource(new ScriptMigrationSource(scripts), NothingFoundMessage(scripts));
    }

    internal static string NothingFoundMessage(string scripts) =>
        $"No migrations or collection definitions were found in {scripts}. Add scripts to its {ScriptFiles.MigrationsFolder}/ and " +
        $"{ScriptFiles.CollectionsFolder}/ folders, e.g. with 'migrate-mongo create <name>'.";
}
