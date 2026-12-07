using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// <c>init</c>: a config and a C# migrations project (or an existing one), or with <c>--js</c> / <c>--ts</c> a config
/// and a JavaScript or TypeScript scripts folder.
/// </summary>
internal sealed class InitCommand(ToolEnvironment environment, ToolOutput output)
{
    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Js && invocation.Ts)
        {
            throw new ToolException(ExitCodes.Failure, "Use either --js or --ts, not both.");
        }

        var configPath = Path.GetFullPath(invocation.ConfigFile ?? ConfigLoader.DefaultFileName, environment.WorkingDirectory);
        if (File.Exists(configPath))
        {
            throw new ToolException(ExitCodes.Failure, $"{environment.Relative(configPath)} already exists.");
        }

        if (invocation.Js || invocation.Ts)
        {
            return await InitScriptsAsync(invocation, configPath, cancellationToken);
        }

        var projectDirectory = Path.GetFullPath(invocation.Project ?? "Migrations", environment.WorkingDirectory);
        var aws = invocation.Auth == "aws";
        var projectName = Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var created = new List<string>();

        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        var existingProject = Directory.Exists(projectDirectory) ? Directory.GetFiles(projectDirectory, "*.csproj").FirstOrDefault() : null;
        if (existingProject is null)
        {
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Migrations"));
            var projectFile = Path.Combine(projectDirectory, projectName + ".csproj");
            var targetFramework = await environment.TargetFramework(cancellationToken);
            await File.WriteAllTextAsync(projectFile, Scaffolding.ProjectFile(targetFramework, ToolInfo.Version, ToolInfo.DefaultDriverVersion, aws), cancellationToken);
            created.Add(projectFile);

            var programFile = Path.Combine(projectDirectory, "Program.cs");
            if (!File.Exists(programFile))
            {
                await File.WriteAllTextAsync(programFile, Scaffolding.ProgramFile, cancellationToken);
                created.Add(programFile);
            }

            var editorConfigFile = Path.Combine(projectDirectory, ".editorconfig");
            if (!File.Exists(editorConfigFile))
            {
                await File.WriteAllTextAsync(editorConfigFile, Scaffolding.EditorConfigFile, cancellationToken);
                created.Add(editorConfigFile);
            }
        }
        else
        {
            var references = aws ? "Kevsoft.MigrateMongo.Runner and Kevsoft.MigrateMongo.Aws" : "Kevsoft.MigrateMongo.Runner";
            output.Progress.Muted($"Using existing project {environment.Relative(existingProject)}; add references to {references} if it doesn't have them.");
        }

        var databaseName = projectName.Split('.')[0].ToLowerInvariant();
        var projectRelative = Path.GetRelativePath(Path.GetDirectoryName(configPath)!, projectDirectory).Replace('\\', '/');
        await File.WriteAllTextAsync(configPath, Scaffolding.ConfigFile(projectRelative, databaseName, aws), cancellationToken);
        created.Insert(0, configPath);

        foreach (var file in created)
        {
            output.Out.Info($"Created {environment.Relative(file)}");
        }

        var next = "Next: set MONGODB_URL, then run `migrate-mongo create <Name>` and `migrate-mongo status`.";
        output.Done(next, new CommandResult { ExitCode = 0, Message = next });
        return ExitCodes.Success;
    }

    /// <summary>
    /// <c>init --js</c> / <c>init --ts</c>: a config with <c>scripts</c> and no project, the scripts folders, and a
    /// jsconfig or tsconfig with a package.json that brings in the <c>@kevsoft/migrate-mongo</c> package (the command
    /// and the types) and TypeScript, so editors show types and <c>npm run typecheck</c> checks the scripts.
    /// </summary>
    private async Task<int> InitScriptsAsync(CliInvocation invocation, string configPath, CancellationToken cancellationToken)
    {
        var language = invocation.Ts ? "--ts" : "--js";
        if (invocation.Auth == "aws")
        {
            throw new ToolException(ExitCodes.Failure, $"--auth aws needs a C# migrations project (it adds the AWS authentication package); leave out {language}.");
        }

        var configDirectory = Path.GetDirectoryName(configPath)!;
        var scriptsDirectory = Path.GetFullPath(invocation.Project ?? configDirectory, environment.WorkingDirectory);
        var created = new List<string> { configPath };
        var updated = new List<string>();

        Directory.CreateDirectory(configDirectory);
        foreach (var folder in new[] { ScriptFiles.MigrationsFolder, ScriptFiles.CollectionsFolder })
        {
            Directory.CreateDirectory(Path.Combine(scriptsDirectory, folder));
        }

        var typeCheckConfig = invocation.Ts ? "tsconfig.json" : "jsconfig.json";
        var typeCheckConfigPath = Path.Combine(scriptsDirectory, typeCheckConfig);
        if (File.Exists(typeCheckConfigPath))
        {
            output.Progress.Muted($"Left the existing {environment.Relative(typeCheckConfigPath)} alone; see the type checking settings in the JavaScript API docs.");
        }
        else
        {
            await File.WriteAllTextAsync(typeCheckConfigPath, invocation.Ts ? Scaffolding.TsConfigFile : Scaffolding.JsConfigFile, cancellationToken);
            created.Add(typeCheckConfigPath);
        }

        // npm runs scripts in package.json's folder, which is only where the tool looks for the config if they're together.
        var configArgument = SamePath(scriptsDirectory, configDirectory)
            ? Scaffolding.ConfigArgument(Path.GetFileName(configPath))
            : null;
        var directoryName = Path.GetFileName(scriptsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var packageJsonPath = Path.Combine(scriptsDirectory, "package.json");
        var existingPackageJson = File.Exists(packageJsonPath) ? await File.ReadAllTextAsync(packageJsonPath, cancellationToken) : null;
        var packageJson = Scaffolding.PackageJson(existingPackageJson, Scaffolding.ToPackageName(directoryName), ToolInfo.Version, typeCheckConfig, configArgument);
        if (packageJson is not null)
        {
            await File.WriteAllTextAsync(packageJsonPath, packageJson, cancellationToken);
            (existingPackageJson is null ? created : updated).Add(packageJsonPath);
        }

        var databaseName = Scaffolding.ToPackageName(directoryName).Split('.', '-')[0];
        var scriptsRelative = Path.GetRelativePath(configDirectory, scriptsDirectory).Replace('\\', '/');
        await File.WriteAllTextAsync(configPath, Scaffolding.ScriptConfigFile(scriptsRelative, databaseName), cancellationToken);

        foreach (var file in created)
        {
            output.Out.Info($"Created {environment.Relative(file)}");
        }

        foreach (var file in updated)
        {
            output.Out.Info($"Updated {environment.Relative(file)}");
        }

        var next = "Next: run `npm install`, set MONGODB_URL, then run `npx migrate-mongo create <name>` and `npx migrate-mongo status`. " +
                   "`npm run typecheck` checks the migrations' types.";
        output.Done(next, new CommandResult { ExitCode = 0, Message = next });
        return ExitCodes.Success;
    }

    private static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
