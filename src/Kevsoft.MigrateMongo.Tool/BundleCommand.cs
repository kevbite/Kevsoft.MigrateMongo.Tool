using System.Globalization;
using System.Runtime.InteropServices;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// <c>bundle</c>: publishes a C# migrations project as one self-contained executable, with the config beside it, to
/// run where there's no .NET.
/// </summary>
internal sealed class BundleCommand(ToolEnvironment environment, ToolOutput output)
{
    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var (configPath, config) = ToolConfig.Load(environment, invocation, projectOnly: true);
        if (config.Scripts is not null)
        {
            throw new ToolException(ExitCodes.Failure,
                "There's nothing to bundle: JavaScript migrations run with the tool itself, including its -bundle Docker image.");
        }

        var configDirectory = Path.GetDirectoryName(configPath)!;
        var outputDirectory = Path.GetFullPath(invocation.Output ?? "bundle", environment.WorkingDirectory);
        var projectFile = ToolConfig.ResolveProjectFile(configPath, config);
        var runtimeIdentifier = invocation.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        var assemblyName = await new DotnetCli(environment, output).GetProjectPropertyAsync(projectFile, "AssemblyName", configDirectory, cancellationToken);

        output.Progress.Muted($"Publishing {environment.Relative(projectFile)} for {runtimeIdentifier}…");
        var started = environment.Time.GetTimestamp();
        var result = await environment.Processes.RunAsync(
            ProcessRunner.DotnetHost,
            [
                "publish", projectFile, "-c", "Release", "-r", runtimeIdentifier, "--self-contained", "true",
                "-p:PublishSingleFile=true", "-p:DebugType=embedded", "-o", outputDirectory, "-nologo", "-v", "q", "-clp:NoSummary",
            ],
            configDirectory,
            cancellationToken);
        if (result.ExitCode != 0)
        {
            await environment.Error.WriteLineAsync(result.StandardOutput.Trim());
            await environment.Error.WriteLineAsync(result.StandardError.Trim());
            throw new ToolException(ExitCodes.BuildFailed, $"Publishing {environment.Relative(projectFile)} for {runtimeIdentifier} failed.");
        }

        var executable = Path.Combine(outputDirectory, assemblyName + (runtimeIdentifier.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ".exe" : ""));
        if (!File.Exists(executable))
        {
            throw new ToolException(ExitCodes.BuildFailed, $"Publishing succeeded but {environment.Relative(executable)} wasn't created. Is the project an Exe (<OutputType>Exe</OutputType>)?");
        }

        // The standalone runner looks for migrate-mongo.yaml in the current directory and then next to itself.
        var bundledConfig = Path.Combine(outputDirectory, ConfigLoader.DefaultFileName);
        if (!string.Equals(Path.GetFullPath(configPath), bundledConfig, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            File.Copy(configPath, bundledConfig, overwrite: true);
        }

        var size = new FileInfo(executable).Length / 1024.0 / 1024.0;
        output.Progress.Muted($"Published in {environment.Time.GetElapsedTime(started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s");

        // A bundle for this machine can be checked straight away; one for another platform can't run here.
        if (string.Equals(runtimeIdentifier, RuntimeInformation.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            var handshake = await new RunnerProcess(environment, output).HandshakeAsync(executable, [], outputDirectory, cancellationToken);
            output.Progress.Muted($"Bundle: Kevsoft.MigrateMongo {handshake.Library} · MongoDB.Driver {handshake.Driver} · .NET {handshake.Runtime}");
        }

        if (output.Json)
        {
            output.Result(new CommandResult { ExitCode = 0, Message = executable });
        }
        else
        {
            output.Out.Info($"Created {environment.Relative(executable)} ({runtimeIdentifier}, {size.ToString("0.0", CultureInfo.InvariantCulture)} MB) and {environment.Relative(bundledConfig)}");
            output.Out.Info($"Run it on a machine without .NET: {environment.Relative(executable)} up [--env <name>], or `migrate-mongo up --runner {environment.Relative(executable)}` for tunnels.");
        }

        return ExitCodes.Success;
    }
}
