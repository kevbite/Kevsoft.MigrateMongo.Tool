using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// Runs a parsed command with the class that handles it (<see cref="VersionCommand"/>, <see cref="InitCommand"/>,
/// <see cref="CreateCommand"/>, <see cref="BundleCommand"/>, and <see cref="RunnerCommand"/> for the rest), and turns
/// the errors a command stops with into its exit code and message.
/// </summary>
internal sealed class ToolCommands(ToolEnvironment environment)
{
    public async Task<int> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        var output = new ToolOutput(environment, invocation.Json);
        try
        {
            return invocation.Command switch
            {
                "version" => new VersionCommand(environment, output).Run(),
                "init" => await new InitCommand(environment, output).RunAsync(invocation, cancellationToken),
                "create" => await new CreateCommand(environment, output).RunAsync(invocation, cancellationToken),
                "bundle" => await new BundleCommand(environment, output).RunAsync(invocation, cancellationToken),
                _ => await new RunnerCommand(environment, output).RunAsync(invocation, cancellationToken),
            };
        }
        catch (ConfigException e)
        {
            return output.Fail(ExitCodes.Failure, e.Message);
        }
        catch (MongoTunnelException e)
        {
            return output.Fail(ExitCodes.Failure, e.Message);
        }
        catch (ToolException e)
        {
            return output.Fail(e.ExitCode, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return output.Fail(ExitCodes.Failure, "Cancelled.");
        }
    }
}
