using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Scripting;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>Finding and reading the config, and the migrations project or folder it points at.</summary>
internal static class ToolConfig
{
    public static (string Path, ResolvedConfig Config) Load(ToolEnvironment environment, CliInvocation invocation, bool projectOnly = false)
    {
        var path = ConfigLoader.Find(invocation.ConfigFile, environment.WorkingDirectory)
                   ?? throw new ConfigException($"No {ConfigLoader.DefaultFileName} found in {environment.WorkingDirectory}. Run `migrate-mongo init` to create one, or pass --file.");
        return (path, ConfigLoader.LoadFile(path, invocation.Environment, projectOnly: projectOnly));
    }

    public static string ResolveProjectFile(string configPath, ResolvedConfig config)
    {
        var project = config.Project ?? throw new ConfigException($"'project' is not set in {configPath}.");
        if (File.Exists(project))
        {
            return project;
        }

        if (Directory.Exists(project))
        {
            var candidates = Directory.GetFiles(project, "*.csproj");
            return candidates.Length switch
            {
                1 => candidates[0],
                0 => throw new ConfigException($"No .csproj file found in '{project}'."),
                _ => throw new ConfigException($"More than one .csproj file found in '{project}'; set 'project' to the file."),
            };
        }

        throw new ConfigException($"Project '{project}' was not found.");
    }

    /// <summary>The folder new migrations go in: the scripts' migrations folder, or the C# project's Migrations folder.</summary>
    public static string MigrationsDirectory(string configPath, ResolvedConfig config) => config.Scripts is { } scripts
        ? Path.Combine(scripts, ScriptFiles.MigrationsFolder)
        : Path.Combine(Path.GetDirectoryName(ResolveProjectFile(configPath, config))!, "Migrations");
}
