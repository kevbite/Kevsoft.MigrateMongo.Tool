using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tunnel;

namespace Kevsoft.MigrateMongo.Tool;

internal sealed class ToolCommands(string workingDirectory)
{
    private ConsoleRenderer _out = new(Console.Out, !Console.IsOutputRedirected);

    // Progress messages go to stderr in --json mode so stdout stays machine readable.
    private ConsoleRenderer _progress = new(Console.Out, !Console.IsOutputRedirected);

    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Json)
        {
            _progress = new ConsoleRenderer(Console.Error, false);
            _out = _progress;
        }

        try
        {
            return invocation.Command switch
            {
                "version" => Version(invocation),
                "init" => await InitAsync(invocation, cancellationToken),
                "create" => await CreateAsync(invocation, cancellationToken),
                "bundle" => await BundleAsync(invocation, cancellationToken),
                _ => await RunInRunnerAsync(invocation, cancellationToken),
            };
        }
        catch (ConfigException e)
        {
            return Fail(invocation, ExitCodes.Failure, e.Message);
        }
        catch (MongoTunnelException e)
        {
            return Fail(invocation, ExitCodes.Failure, e.Message);
        }
        catch (ToolException e)
        {
            return Fail(invocation, e.ExitCode, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(invocation, ExitCodes.Failure, "Cancelled.");
        }
    }

    private static int Version(CliInvocation invocation)
    {
        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = ToolInfo.Description });
        }
        else
        {
            Console.Out.WriteLine(ToolInfo.Description);
        }

        return ExitCodes.Success;
    }

    private async Task<int> InitAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var configPath = Path.GetFullPath(invocation.ConfigFile ?? ConfigLoader.DefaultFileName, workingDirectory);
        if (File.Exists(configPath))
        {
            throw new ToolException(ExitCodes.Failure, $"{Relative(configPath)} already exists.");
        }

        if (invocation.Js && invocation.Ts)
        {
            throw new ToolException(ExitCodes.Failure, "Use either --js or --ts, not both.");
        }

        if (invocation.Js || invocation.Ts)
        {
            return await InitScriptsAsync(invocation, configPath, cancellationToken);
        }

        var projectDirectory = Path.GetFullPath(invocation.Project ?? "Migrations", workingDirectory);
        var aws = invocation.Auth == "aws";
        var projectName = Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var created = new List<string>();

        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        var existingProject = Directory.Exists(projectDirectory) ? Directory.GetFiles(projectDirectory, "*.csproj").FirstOrDefault() : null;
        if (existingProject is null)
        {
            Directory.CreateDirectory(Path.Combine(projectDirectory, "Migrations"));
            var projectFile = Path.Combine(projectDirectory, projectName + ".csproj");
            var targetFramework = await DetectTargetFrameworkAsync(cancellationToken);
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
            _progress.Muted($"Using existing project {Relative(existingProject)}; add references to {references} if it doesn't have them.");
        }

        var databaseName = projectName.Split('.')[0].ToLowerInvariant();
        var projectRelative = Path.GetRelativePath(Path.GetDirectoryName(configPath)!, projectDirectory).Replace('\\', '/');
        await File.WriteAllTextAsync(configPath, Scaffolding.ConfigFile(projectRelative, databaseName, aws), cancellationToken);
        created.Insert(0, configPath);

        foreach (var file in created)
        {
            _out.Info($"Created {Relative(file)}");
        }

        var next = "Next: set MONGODB_URL, then run `migrate-mongo create <Name>` and `migrate-mongo status`.";
        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = next });
        }
        else
        {
            _out.Info(next);
        }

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
        var scriptsDirectory = Path.GetFullPath(invocation.Project ?? configDirectory, workingDirectory);
        var created = new List<string> { configPath };
        var updated = new List<string>();

        Directory.CreateDirectory(configDirectory);
        foreach (var folder in new[] { ScriptMigrationSource.MigrationsFolder, ScriptMigrationSource.CollectionsFolder })
        {
            Directory.CreateDirectory(Path.Combine(scriptsDirectory, folder));
        }

        var typeCheckConfig = invocation.Ts ? "tsconfig.json" : "jsconfig.json";
        var typeCheckConfigPath = Path.Combine(scriptsDirectory, typeCheckConfig);
        if (File.Exists(typeCheckConfigPath))
        {
            _progress.Muted($"Left the existing {Relative(typeCheckConfigPath)} alone; see the type checking settings in the JavaScript API docs.");
        }
        else
        {
            await File.WriteAllTextAsync(typeCheckConfigPath, invocation.Ts ? Scaffolding.TsConfigFile : Scaffolding.JsConfigFile, cancellationToken);
            created.Add(typeCheckConfigPath);
        }

        // npm runs scripts in package.json's folder, which is only where the tool looks for the config if they're together.
        var configArgument = Path.GetFullPath(scriptsDirectory) == Path.GetFullPath(configDirectory)
            ? Path.GetFileName(configPath) == ConfigLoader.DefaultFileName ? "" : $" --file {Path.GetFileName(configPath)}"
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
            _out.Info($"Created {Relative(file)}");
        }

        foreach (var file in updated)
        {
            _out.Info($"Updated {Relative(file)}");
        }

        var next = "Next: run `npm install`, set MONGODB_URL, then run `npx migrate-mongo create <name>` and `npx migrate-mongo status`. " +
                   "`npm run typecheck` checks the migrations' types.";
        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = next });
        }
        else
        {
            _out.Info(next);
        }

        return ExitCodes.Success;
    }

    private async Task<int> CreateAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var className = Scaffolding.ToClassName(invocation.Name ?? "")
                        ?? throw new ToolException(ExitCodes.Failure, $"'{invocation.Name}' isn't a valid migration name; use something like AddEmailIndexToUsers.");
        var (configPath, config) = LoadConfig(invocation, projectOnly: true);
        if (invocation.Js && invocation.Ts)
        {
            throw new ToolException(ExitCodes.Failure, "Use either --js or --ts, not both.");
        }

        if (invocation.Js || invocation.Ts || (config.Project is null && config.Scripts is not null))
        {
            return await CreateScriptAsync(invocation, configPath, config, className, cancellationToken);
        }

        var projectFile = ResolveProjectFile(configPath, config);
        string? template = null;
        if (!invocation.Minimal && config.MigrationTemplate is { } templatePath)
        {
            template = File.Exists(templatePath)
                ? File.ReadAllText(templatePath)
                : throw new ConfigException($"Migration template '{templatePath}' (migrationTemplate in {configPath}) was not found.");
        }

        var migrationsDirectory = Path.Combine(Path.GetDirectoryName(projectFile)!, "Migrations");
        Directory.CreateDirectory(migrationsDirectory);

        var id = NewMigrationId(configPath, config);

        var path = Path.Combine(migrationsDirectory, $"M{id}_{className}.cs");
        var rootNamespace = Scaffolding.ToNamespace(Path.GetFileNameWithoutExtension(projectFile));
        var @namespace = rootNamespace + ".Migrations";
        var name = Scaffolding.ToKebabCase(className);
        File.WriteAllText(path, template is not null
            ? Scaffolding.RenderMigrationTemplate(template, @namespace, id, className, name)
            : invocation.Minimal
                ? Scaffolding.MinimalMigrationFile(@namespace, id, className, name)
                : Scaffolding.MigrationFile(@namespace, id, className, name));

        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = path, Applied = [id] });
        }
        else
        {
            _out.Info($"Created {Relative(path)}");
        }

        return ExitCodes.Success;
    }

    private async Task<int> CreateScriptAsync(CliInvocation invocation, string configPath, ResolvedConfig config, string className, CancellationToken cancellationToken)
    {
        var scripts = config.Scripts ?? throw new ConfigException($"'scripts' is not set in {configPath}; add `scripts: <folder>` for JavaScript migrations.");
        var migrationsDirectory = Path.Combine(scripts, ScriptMigrationSource.MigrationsFolder);
        Directory.CreateDirectory(migrationsDirectory);

        var id = NewMigrationId(configPath, config);

        var typeScript = invocation.Ts || (!invocation.Js && IsTypeScriptProject(scripts, migrationsDirectory));
        var path = Path.Combine(migrationsDirectory, $"{id}-{Scaffolding.ToKebabCase(className)}{(typeScript ? ".ts" : ".js")}");
        await File.WriteAllTextAsync(path, invocation.Minimal ? Scaffolding.MinimalScriptMigrationFile(typeScript) : Scaffolding.ScriptMigrationFile(typeScript), cancellationToken);

        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = path, Applied = [id] });
        }
        else
        {
            _out.Info($"Created {Relative(path)}");
        }

        return ExitCodes.Success;
    }

    /// <summary>New migrations are in the language of the newest one, or TypeScript in a new project with a tsconfig.json.</summary>
    private static bool IsTypeScriptProject(string scripts, string migrationsDirectory)
    {
        var newest = Directory.EnumerateFiles(migrationsDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null && ScriptMigrationSource.IsScriptFile(name))
            .Max(StringComparer.Ordinal);
        return newest is not null
            ? ScriptMigrationSource.IsTypeScriptFile(newest)
            : File.Exists(Path.Combine(scripts, "tsconfig.json"));
    }

    private async Task<int> BundleAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var (configPath, config) = LoadConfig(invocation, projectOnly: true);
        if (config.Project is null && config.Scripts is not null)
        {
            throw new ToolException(ExitCodes.Failure,
                "There's nothing to bundle: JavaScript migrations run with the tool itself, including its -bundle Docker image.");
        }

        var configDirectory = Path.GetDirectoryName(configPath)!;
        var outputDirectory = Path.GetFullPath(invocation.Output ?? "bundle", workingDirectory);
        var scriptsDirectories = BundledScriptsDirectories(configPath, outputDirectory);
        var projectFile = ResolveProjectFile(configPath, config);
        var runtimeIdentifier = invocation.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        var assemblyName = await GetProjectPropertyAsync(projectFile, "AssemblyName", configDirectory, cancellationToken);

        _progress.Muted($"Publishing {Relative(projectFile)} for {runtimeIdentifier}…");
        var stopwatch = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(
            ProcessRunner.DotnetHost,
            [
                "publish", projectFile, "-c", "Release", "-r", runtimeIdentifier, "--self-contained", "true",
                "-p:PublishSingleFile=true", "-p:DebugType=embedded", "-o", outputDirectory, "-nologo", "-v", "q", "-clp:NoSummary",
            ],
            configDirectory,
            cancellationToken);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine(result.StandardOutput.Trim());
            Console.Error.WriteLine(result.StandardError.Trim());
            throw new ToolException(ExitCodes.BuildFailed, $"Publishing {Relative(projectFile)} for {runtimeIdentifier} failed.");
        }

        var executable = Path.Combine(outputDirectory, assemblyName + (runtimeIdentifier.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ".exe" : ""));
        if (!File.Exists(executable))
        {
            throw new ToolException(ExitCodes.BuildFailed, $"Publishing succeeded but {Relative(executable)} wasn't created. Is the project an Exe (<OutputType>Exe</OutputType>)?");
        }

        // The standalone runner looks for migrate-mongo.yaml in the current directory and then next to itself.
        var bundledConfig = Path.Combine(outputDirectory, ConfigLoader.DefaultFileName);
        if (!string.Equals(Path.GetFullPath(configPath), bundledConfig, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            File.Copy(configPath, bundledConfig, overwrite: true);
        }

        // A mixed project's JavaScript migrations run from source, so they go next to the config at the same relative path.
        // Each copy replaces the last, so scripts deleted or renamed since can't linger and run.
        if (!SamePath(configDirectory, outputDirectory))
        {
            foreach (var scripts in scriptsDirectories)
            {
                var destination = Path.Combine(outputDirectory, Path.GetRelativePath(configDirectory, scripts));
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, recursive: true);
                }

                CopyScripts(scripts, destination, outputDirectory);
            }
        }

        var size = new FileInfo(executable).Length / 1024.0 / 1024.0;
        _progress.Muted($"Published in {stopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s");

        // A bundle for this machine can be checked straight away; one for another platform can't run here.
        if (string.Equals(runtimeIdentifier, RuntimeInformation.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            var handshake = await HandshakeAsync(executable, [], outputDirectory, cancellationToken);
            _progress.Muted($"Bundle: Kevsoft.MigrateMongo {handshake.Library} · MongoDB.Driver {handshake.Driver} · .NET {handshake.Runtime}");
        }

        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = 0, Message = executable });
        }
        else
        {
            _out.Info($"Created {Relative(executable)} ({runtimeIdentifier}, {size.ToString("0.0", CultureInfo.InvariantCulture)} MB) and {Relative(bundledConfig)}");
            _out.Info($"Run it on a machine without .NET: {Relative(executable)} up [--env <name>], or `migrate-mongo up --runner {Relative(executable)}` for tunnels.");
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// The scripts folders a mixed project's bundle has to carry: the base config's and every environment's, since the
    /// bundled config keeps them all. Each must be a relative path to a folder inside the config file's directory, so the
    /// bundled config still finds it wherever the bundle is deployed, and the output mustn't overlap it.
    /// </summary>
    private static List<string> BundledScriptsDirectories(string configPath, string outputDirectory)
    {
        var configDirectory = Path.GetDirectoryName(configPath)!;
        var yaml = File.ReadAllText(configPath);
        var directories = new List<(string Path, string Description)>();
        foreach (var environment in ConfigLoader.EnvironmentNames(yaml).Prepend(null))
        {
            var setting = ConfigLoader.Load(yaml, environment, projectOnly: true).Scripts;
            if (setting is null)
            {
                continue;
            }

            var where = environment is null ? "scripts" : $"scripts (environment {environment})";
            if (Path.IsPathRooted(setting) || setting == "~" || setting.StartsWith("~/", StringComparison.Ordinal) || setting.StartsWith("~\\", StringComparison.Ordinal))
            {
                throw new ConfigException(
                    $"{where}: {setting} is an absolute path, which won't exist where the bundle is deployed. " +
                    "Use a path relative to migrate-mongo.yaml to bundle the JavaScript migrations.");
            }

            var scripts = Path.GetFullPath(setting, configDirectory);
            if (SamePath(scripts, configDirectory))
            {
                throw new ConfigException(
                    $"{where}: {setting} is the folder of migrate-mongo.yaml itself, so a bundle would copy the whole project. " +
                    "Move the JavaScript migrations into a subfolder (e.g. scripts: scripts) to bundle them.");
            }

            if (!IsWithin(scripts, configDirectory))
            {
                throw new ConfigException(
                    $"{where}: {setting} is outside the folder of migrate-mongo.yaml, so a bundle can't carry it. " +
                    "Move the JavaScript migrations into that folder (or a subfolder) to bundle them.");
            }

            if (!Directory.Exists(scripts))
            {
                throw new ConfigException($"{where}: {setting} doesn't exist, so there are no JavaScript migrations to bundle.");
            }

            directories.Add((scripts, $"{where}: {setting}"));
        }

        // Every copy's destination is deleted and refilled, so check it against every source, not just its own: one
        // environment's copy mustn't delete or land in another's source. Output nested inside a source is fine, since
        // copying skips the output folder.
        if (!SamePath(configDirectory, outputDirectory))
        {
            foreach (var (target, targetDescription) in directories)
            {
                var destination = Path.Combine(outputDirectory, Path.GetRelativePath(configDirectory, target));
                foreach (var (source, sourceDescription) in directories)
                {
                    var outputInsideSource = IsWithin(outputDirectory, source) && !SamePath(outputDirectory, source);
                    if (IsWithin(source, destination) || (IsWithin(destination, source) && !outputInsideSource))
                    {
                        var copied = SamePath(source, target) ? "" : $" (the copy of {targetDescription})";
                        throw new ConfigException(
                            $"The output folder {outputDirectory} overlaps {sourceDescription}{copied}, so the scripts would be " +
                            "copied into themselves. Choose another output folder with -o.");
                    }
                }
            }
        }

        // Parents first, so a nested environment's folder is copied after (not deleted by) the one around it.
        return [.. directories.Select(d => d.Path).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).OrderBy(d => d.Length)];
    }

    private static void CopyScripts(string source, string destination, string outputDirectory)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (name is "node_modules" or "bin" or "obj" or ".git" || SamePath(directory, outputDirectory))
            {
                continue;
            }

            CopyScripts(directory, Path.Combine(destination, name), outputDirectory);
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether <paramref name="path"/> is <paramref name="directory"/> or somewhere under it.</summary>
    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private async Task<int> RunInRunnerAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var (configPath, config) = LoadConfig(invocation);
        var configDirectory = Path.GetDirectoryName(configPath)!;

        string runnerPath;
        var buildless = false;
        if (invocation.Runner is not null)
        {
            runnerPath = Path.GetFullPath(invocation.Runner, workingDirectory);
            if (!File.Exists(runnerPath))
            {
                throw new ToolException(ExitCodes.Failure, $"Runner '{invocation.Runner}' was not found.");
            }
        }
        else if (config.Project is null && config.Scripts is not null)
        {
            if (!Directory.Exists(config.Scripts))
            {
                throw new ConfigException($"The scripts folder '{config.Scripts}' (scripts in {configPath}) was not found.");
            }

            // Script-only projects have nothing to build: the tool runs them itself, as its own runner process.
            runnerPath = Environment.ProcessPath ?? throw new ToolException(ExitCodes.Failure, "Can't find the tool's own executable to run the scripts.");
            buildless = true;
        }
        else
        {
            var projectFile = ResolveProjectFile(configPath, config);
            if (!invocation.NoBuild)
            {
                await BuildAsync(projectFile, configDirectory, cancellationToken);
            }

            runnerPath = await GetTargetPathAsync(projectFile, configDirectory, cancellationToken);
        }

        var (fileName, prefix) = runnerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? (ProcessRunner.DotnetHost, new[] { runnerPath })
            : buildless && IsDotnetHost(runnerPath)
                ? (runnerPath, new[] { Path.Combine(AppContext.BaseDirectory, "migrate-mongo.dll") })
                : (runnerPath, Array.Empty<string>());

        var handshake = await HandshakeAsync(fileName, prefix, configDirectory, cancellationToken);
        var protocol = handshake.Protocol.Intersect(ProtocolVersions.Supported).DefaultIfEmpty(0).Max();
        if (protocol == 0)
        {
            var supported = string.Join(", ", ProtocolVersions.Supported);
            var theirs = string.Join(", ", handshake.Protocol);
            var advice = handshake.Protocol.DefaultIfEmpty(0).Min() > ProtocolVersions.Supported.Max()
                ? "Update the tool: dotnet tool update Kevsoft.MigrateMongo.Tool"
                : "Update the Kevsoft.MigrateMongo.Runner package in your migrations project.";
            throw new ToolException(ExitCodes.ProtocolMismatch,
                $"The runner uses Kevsoft.MigrateMongo {handshake.Library} (protocol {theirs}); this tool supports protocol {supported}. {advice}");
        }

        _progress.Muted($"Runner: Kevsoft.MigrateMongo {handshake.Library} · MongoDB.Driver {handshake.Driver} · .NET {handshake.Runtime} · protocol {protocol}");

        if (config.Scripts is not null && protocol < ProtocolVersions.Scripts)
        {
            // An older runner would ignore `scripts` and run only the C# migrations.
            throw new ToolException(ExitCodes.ProtocolMismatch,
                $"The runner uses Kevsoft.MigrateMongo {handshake.Library}, which can't run JavaScript migrations (scripts in {configPath}). " +
                "Update the Kevsoft.MigrateMongo.Runner package in your migrations project.");
        }

        using var tunnel = config.Tunnel is null
            ? null
            : await new SshTunnelProvider().OpenAsync(
                config.Tunnel,
                config.MongoUrl,
                new MongoTunnelOptions { DriverVersion = handshake.Driver, SkipHostKeyCheck = invocation.InsecureSkipHostKeyCheck, Warn = _progress.Warning },
                cancellationToken);
        if (tunnel is not null)
        {
            if (invocation.InsecureSkipHostKeyCheck)
            {
                _progress.Warning("The SSH server's host key was not verified (--insecure-skip-host-key-check).");
            }

            _progress.Muted($"Tunnel: {tunnel.Description}");
            config.MongoUrl = tunnel.MongoUrl;
        }

        var request = new RunnerRequest
        {
            Protocol = protocol,
            Command = invocation.Command,
            Arguments = invocation.Arguments,
            Config = config,
            Tool = ToolInfo.Description,
        };

        return await RunProtocolAsync(fileName, prefix, protocol, request, configDirectory, invocation.Json, cancellationToken);
    }

    private async Task<int> RunProtocolAsync(
        string fileName,
        string[] prefix,
        int protocol,
        RunnerRequest request,
        string workingDir,
        bool json,
        CancellationToken cancellationToken)
    {
        var info = ProcessRunner.StartInfo(fileName, [.. prefix, ProtocolVersions.ProtocolArgument, protocol.ToString(CultureInfo.InvariantCulture)], workingDir);
        info.RedirectStandardInput = true;

        using var process = ProcessRunner.Start(info);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                Console.Error.WriteLine(e.Data);
            }
        };
        process.BeginErrorReadLine();

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJsonContext.Default.RunnerRequest));
        await process.StandardInput.FlushAsync(CancellationToken.None);

        await using var registration = cancellationToken.Register(() =>
        {
            try
            {
                _progress.Muted("Cancelling…");
                process.StandardInput.WriteLine(JsonSerializer.Serialize(new RunnerControl { Type = "cancel" }, ProtocolJsonContext.Default.RunnerControl));
                process.StandardInput.Flush();
            }
            catch (Exception)
            {
                // The runner already exited.
            }
        });

        CommandResult? result = null;
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            RunnerEvent? runnerEvent = null;
            try
            {
                runnerEvent = JsonSerializer.Deserialize(line, ProtocolJsonContext.Default.RunnerEvent);
            }
            catch (JsonException)
            {
            }

            if (runnerEvent is null)
            {
                Console.Error.WriteLine(line);
                continue;
            }

            if (runnerEvent.Type == EventTypes.Result)
            {
                result = runnerEvent.Result;
            }

            if (json)
            {
                Console.Out.WriteLine(line);
                Console.Out.Flush();
            }
            else
            {
                _out.Render(runnerEvent);
            }
        }

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }

        await process.WaitForExitAsync(CancellationToken.None);

        if (result is null)
        {
            throw new ToolException(ExitCodes.Failure, $"The runner exited unexpectedly with code {process.ExitCode} without reporting a result.");
        }

        return result.ExitCode;
    }

    private static async Task<HandshakeInfo> HandshakeAsync(string fileName, string[] prefix, string workingDir, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(fileName, [.. prefix, ProtocolVersions.HandshakeArgument], workingDir, cancellationToken);
        var line = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        HandshakeInfo? handshake = null;
        if (result.ExitCode == 0 && line is not null)
        {
            try
            {
                handshake = JsonSerializer.Deserialize(line, ProtocolJsonContext.Default.HandshakeInfo);
            }
            catch (JsonException)
            {
            }
        }

        return handshake ?? throw new ToolException(ExitCodes.ProtocolMismatch,
            "The migrations project didn't respond to the migrate-mongo handshake. Make sure its Program.cs calls " +
            "`return await MigrateMongoRunner.RunAsync(args);` and it references Kevsoft.MigrateMongo.Runner." +
            Environment.NewLine + (result.StandardOutput + result.StandardError).Trim());
    }

    private async Task BuildAsync(string projectFile, string workingDir, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await ProcessRunner.RunAsync(
            ProcessRunner.DotnetHost,
            ["build", projectFile, "-nologo", "-v", "q", "-clp:NoSummary"],
            workingDir,
            cancellationToken);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine(result.StandardOutput.Trim());
            Console.Error.WriteLine(result.StandardError.Trim());
            throw new ToolException(ExitCodes.BuildFailed, $"Building {Relative(projectFile)} failed.");
        }

        _progress.Muted($"Built {Relative(projectFile)} ({stopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s)");
    }

    private static async Task<string> GetTargetPathAsync(string projectFile, string workingDir, CancellationToken cancellationToken)
    {
        var targetPath = await GetProjectPropertyAsync(projectFile, "TargetPath", workingDir, cancellationToken);
        if (!File.Exists(targetPath))
        {
            throw new ToolException(ExitCodes.BuildFailed, $"{targetPath} doesn't exist. Build the project, or run without --no-build.");
        }

        return targetPath;
    }

    private static async Task<string> GetProjectPropertyAsync(string projectFile, string property, string workingDir, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            ProcessRunner.DotnetHost,
            ["msbuild", projectFile, "-nologo", $"-getProperty:{property}"],
            workingDir,
            cancellationToken);
        var value = result.StandardOutput.Trim();
        if (result.ExitCode != 0 || value.Length == 0)
        {
            throw new ToolException(ExitCodes.BuildFailed,
                $"Couldn't determine the {property} of {projectFile}. Projects with multiple target frameworks aren't supported; set a single <TargetFramework>." +
                Environment.NewLine + (result.StandardOutput + result.StandardError).Trim());
        }

        return value;
    }

    private async Task<string> DetectTargetFrameworkAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(ProcessRunner.DotnetHost, ["--version"], workingDirectory, cancellationToken);
            var major = result.StandardOutput.Trim().Split('.')[0];
            if (result.ExitCode == 0 && int.TryParse(major, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) && version >= 10)
            {
                return $"net{version}.0";
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }

        return "net10.0";
    }

    private (string Path, ResolvedConfig Config) LoadConfig(CliInvocation invocation, bool projectOnly = false)
    {
        var path = ConfigLoader.Find(invocation.ConfigFile, workingDirectory)
                   ?? throw new ConfigException($"No {ConfigLoader.DefaultFileName} found in {workingDirectory}. Run `migrate-mongo init` to create one, or pass --file.");
        return (path, ConfigLoader.LoadFile(path, invocation.Environment, projectOnly: projectOnly));
    }

    /// <summary>
    /// A new migration id. Ids must be unique across the C# and JavaScript migrations, so it steps forward a second while
    /// one created in the same second exists in either.
    /// </summary>
    private static string NewMigrationId(string configPath, ResolvedConfig config)
    {
        string? csharpDirectory = null;
        if (config.Project is not null)
        {
            try
            {
                csharpDirectory = Path.Combine(Path.GetDirectoryName(ResolveProjectFile(configPath, config))!, "Migrations");
            }
            catch (ConfigException)
            {
                // Creating a script doesn't need the project; there are no C# ids to avoid if it can't be found.
            }
        }

        var scriptsDirectory = config.Scripts is { } scripts ? Path.Combine(scripts, ScriptMigrationSource.MigrationsFolder) : null;

        var time = DateTime.UtcNow;
        while (true)
        {
            var id = Scaffolding.NewId(time);
            if (!Exists(csharpDirectory, $"M{id}_*.cs") && !ScriptExists(scriptsDirectory, id))
            {
                return id;
            }

            time = time.AddSeconds(1);
        }

        static bool Exists(string? directory, string pattern) => directory is not null && Directory.Exists(directory) && Directory.GetFiles(directory, pattern).Length > 0;

        static bool ScriptExists(string? directory, string id) =>
            directory is not null && Directory.Exists(directory) &&
            Directory.EnumerateFiles(directory, $"{id}*")
                .Select(Path.GetFileName)
                .Any(name => name is not null && ScriptMigrationSource.IsScriptFile(name) && name.Length > id.Length && name[id.Length] is '-' or '_');
    }

    private static string ResolveProjectFile(string configPath, ResolvedConfig config)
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

    private static int Fail(CliInvocation invocation, int exitCode, string message)
    {
        if (invocation.Json)
        {
            WriteJsonResult(new CommandResult { ExitCode = exitCode, Message = message });
        }
        else
        {
            new ConsoleRenderer(Console.Error, !Console.IsErrorRedirected).Error(message);
        }

        return exitCode;
    }

    private static void WriteJsonResult(CommandResult result)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new RunnerEvent { Type = EventTypes.Result, Result = result }, ProtocolJsonContext.Default.RunnerEvent));
        Console.Out.Flush();
    }

    private string Relative(string path) => Path.GetRelativePath(workingDirectory, path);

    private static bool IsDotnetHost(string path) =>
        Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
}

internal sealed class ToolException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}
