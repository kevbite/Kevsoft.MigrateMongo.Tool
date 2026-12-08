using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tunnel;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// Every command that works on the database (<c>status</c>, <c>up</c>, <c>down</c>, ...): it runs in a runner, the C#
/// project's own (built first), one given with <c>--runner</c>, or the tool itself for scripts, through an SSH tunnel
/// when the config has one.
/// </summary>
internal sealed class RunnerCommand(ToolEnvironment environment, ToolOutput output)
{
    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var (configPath, config) = ToolConfig.Load(environment, invocation);
        var configDirectory = Path.GetDirectoryName(configPath)!;

        string runnerPath;
        var buildless = false;
        if (invocation.Runner is not null)
        {
            if (config.Scripts is not null)
            {
                throw new ToolException(ExitCodes.Failure,
                    "--runner is for C# projects: JavaScript migrations (scripts) always run with the tool itself.");
            }

            runnerPath = Path.GetFullPath(invocation.Runner, environment.WorkingDirectory);
            if (!File.Exists(runnerPath))
            {
                throw new ToolException(ExitCodes.Failure, $"Runner '{invocation.Runner}' was not found.");
            }
        }
        else if (config.Scripts is not null)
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
            var projectFile = ToolConfig.ResolveProjectFile(configPath, config);
            var dotnet = new DotnetCli(environment, output);
            if (!invocation.NoBuild)
            {
                await dotnet.BuildAsync(projectFile, configDirectory, cancellationToken);
            }

            runnerPath = await dotnet.GetTargetPathAsync(projectFile, configDirectory, cancellationToken);
        }

        var (fileName, prefix) = runnerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? (ProcessRunner.DotnetHost, new[] { runnerPath })
            : buildless && IsDotnetHost(runnerPath)
                ? (runnerPath, new[] { Path.Combine(AppContext.BaseDirectory, "migrate-mongo.dll") })
                : (runnerPath, Array.Empty<string>());

        var runner = new RunnerProcess(environment, output);
        var handshake = await runner.HandshakeAsync(fileName, prefix, configDirectory, cancellationToken);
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

        output.Progress.Muted($"Runner: Kevsoft.MigrateMongo {handshake.Library} · MongoDB.Driver {handshake.Driver} · .NET {handshake.Runtime} · protocol {protocol}");

        using var tunnel = config.Tunnel is null
            ? null
            : await new SshTunnelProvider().OpenAsync(
                config.Tunnel,
                config.MongoUrl,
                new MongoTunnelOptions { DriverVersion = handshake.Driver, SkipHostKeyCheck = invocation.InsecureSkipHostKeyCheck, Warn = output.Progress.Warning },
                cancellationToken);
        if (tunnel is not null)
        {
            if (invocation.InsecureSkipHostKeyCheck)
            {
                output.Progress.Warning("The SSH server's host key was not verified (--insecure-skip-host-key-check).");
            }

            output.Progress.Muted($"Tunnel: {tunnel.Description}");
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

        return await runner.RunAsync(fileName, prefix, protocol, request, configDirectory, cancellationToken);
    }

    private static bool IsDotnetHost(string path) =>
        Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
}
