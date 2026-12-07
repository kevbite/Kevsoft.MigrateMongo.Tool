using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// <c>create &lt;Name&gt;</c>: a new migration file, named with the current time, in the C# project or the scripts
/// folder, from the config's <c>migrationTemplate</c> or the built-in one.
/// </summary>
internal sealed class CreateCommand(ToolEnvironment environment, ToolOutput output)
{
    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Js && invocation.Ts)
        {
            throw new ToolException(ExitCodes.Failure, "Use either --js or --ts, not both.");
        }

        var className = Scaffolding.ToClassName(invocation.Name ?? "")
                        ?? throw new ToolException(ExitCodes.Failure, $"'{invocation.Name}' isn't a valid migration name; use something like AddEmailIndexToUsers.");
        var (configPath, config) = ToolConfig.Load(environment, invocation, projectOnly: true);
        if (invocation.Js || invocation.Ts || config.Scripts is not null)
        {
            return await CreateScriptAsync(invocation, configPath, config, className, cancellationToken);
        }

        var projectFile = ToolConfig.ResolveProjectFile(configPath, config);
        string? template = null;
        if (!invocation.Minimal && config.MigrationTemplate is { } templatePath)
        {
            if (!File.Exists(templatePath))
            {
                throw new ConfigException($"Migration template '{templatePath}' (migrationTemplate in {configPath}) was not found.");
            }

            template = await File.ReadAllTextAsync(templatePath, cancellationToken);
        }

        var migrationsDirectory = ToolConfig.MigrationsDirectory(configPath, config);
        Directory.CreateDirectory(migrationsDirectory);

        var id = NewMigrationId(migrationsDirectory, scriptProject: false);

        var path = Path.Combine(migrationsDirectory, $"M{id}_{className}.cs");
        var rootNamespace = Scaffolding.ToNamespace(Path.GetFileNameWithoutExtension(projectFile));
        var @namespace = rootNamespace + ".Migrations";
        var name = Scaffolding.ToKebabCase(className);
        await File.WriteAllTextAsync(path, template is not null
            ? Scaffolding.RenderMigrationTemplate(template, @namespace, id, className, name)
            : invocation.Minimal
                ? Scaffolding.MinimalMigrationFile(@namespace, id, className, name)
                : Scaffolding.MigrationFile(@namespace, id, className, name), cancellationToken);

        output.Done($"Created {environment.Relative(path)}", new CommandResult { ExitCode = 0, Message = path, Applied = [id] });
        return ExitCodes.Success;
    }

    private async Task<int> CreateScriptAsync(CliInvocation invocation, string configPath, ResolvedConfig config, string className, CancellationToken cancellationToken)
    {
        var flag = invocation.Ts ? "--ts" : "--js";
        var scripts = config.Scripts ?? throw new ConfigException(
            $"{flag} needs a JavaScript project (`scripts` in {configPath}), but this is a C# project; leave out {flag}, or run `migrate-mongo init {flag}` for a JavaScript one.");
        var migrationsDirectory = ToolConfig.MigrationsDirectory(configPath, config);
        Directory.CreateDirectory(migrationsDirectory);

        string? template = null;
        bool? templateIsTypeScript = null;
        if (!invocation.Minimal && config.MigrationTemplate is { } templatePath)
        {
            templateIsTypeScript = ScriptTemplateLanguage(templatePath) ?? throw new ConfigException(
                $"Migration template '{templatePath}' (migrationTemplate in {configPath}) isn't a JavaScript or TypeScript template; " +
                "name it like migration.js.template or migration.ts.template.");
            template = File.Exists(templatePath)
                ? await File.ReadAllTextAsync(templatePath, cancellationToken)
                : throw new ConfigException($"Migration template '{templatePath}' (migrationTemplate in {configPath}) was not found.");
            if ((invocation.Js && templateIsTypeScript.Value) || (invocation.Ts && !templateIsTypeScript.Value))
            {
                throw new ToolException(ExitCodes.Failure,
                    $"{flag} doesn't match the {(templateIsTypeScript.Value ? "TypeScript" : "JavaScript")} migrationTemplate; leave out {flag}, or add --minimal to skip the template.");
            }
        }

        var id = NewMigrationId(migrationsDirectory, scriptProject: true);

        var typeScript = templateIsTypeScript ?? (invocation.Ts || (!invocation.Js && IsTypeScriptProject(scripts, migrationsDirectory)));
        var name = Scaffolding.ToKebabCase(className);
        var path = Path.Combine(migrationsDirectory, $"{id}-{name}{(typeScript ? ".ts" : ".js")}");
        await File.WriteAllTextAsync(path, template is not null
            ? Scaffolding.RenderScriptMigrationTemplate(template, id, className, name)
            : invocation.Minimal
                ? Scaffolding.MinimalScriptMigrationFile(typeScript)
                : Scaffolding.ScriptMigrationFile(typeScript), cancellationToken);

        output.Done($"Created {environment.Relative(path)}", new CommandResult { ExitCode = 0, Message = path, Applied = [id] });
        return ExitCodes.Success;
    }

    /// <summary>
    /// Whether a script template is TypeScript, from its extension with any trailing <c>.template</c> dropped
    /// (<c>migration.ts.template</c>); null when it's neither JavaScript nor TypeScript.
    /// </summary>
    private static bool? ScriptTemplateLanguage(string templatePath)
    {
        var name = Path.GetFileName(templatePath);
        if (name.EndsWith(".template", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^".template".Length];
        }

        return ScriptFiles.IsScript(name) ? ScriptFiles.IsTypeScript(name) : null;
    }

    /// <summary>New migrations are in the language of the newest one, or TypeScript in a new project with a tsconfig.json.</summary>
    private static bool IsTypeScriptProject(string scripts, string migrationsDirectory)
    {
        var newest = Directory.EnumerateFiles(migrationsDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null && ScriptFiles.IsScript(name))
            .Max(StringComparer.Ordinal);
        return newest is not null
            ? ScriptFiles.IsTypeScript(newest)
            : File.Exists(Path.Combine(scripts, "tsconfig.json"));
    }

    /// <summary>A new migration id: the current time, stepped forward a second while one created in that second exists.</summary>
    private string NewMigrationId(string directory, bool scriptProject)
    {
        var time = environment.Time.GetUtcNow().UtcDateTime;
        while (true)
        {
            var id = Scaffolding.NewId(time);
            if (!Exists(id))
            {
                return id;
            }

            time = time.AddSeconds(1);
        }

        bool Exists(string id) =>
            Directory.Exists(directory) &&
            Directory.EnumerateFiles(directory)
                .Select(Path.GetFileName)
                .Any(name => name is not null && (scriptProject
                    ? ScriptFiles.IsScript(name) && name.StartsWith(id, StringComparison.Ordinal) && name.Length > id.Length && name[id.Length] is '-' or '_'
                    : name.StartsWith($"M{id}_", StringComparison.Ordinal) && name.EndsWith(".cs", StringComparison.Ordinal)));
    }
}
