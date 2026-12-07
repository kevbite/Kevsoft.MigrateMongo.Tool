using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary><c>version</c>: the tool's version and the library and driver versions it was built with.</summary>
internal sealed class VersionCommand(ToolEnvironment environment, ToolOutput output)
{
    public int Run()
    {
        if (output.Json)
        {
            output.Result(new CommandResult { ExitCode = 0, Message = ToolInfo.Description });
        }
        else
        {
            environment.Output.WriteLine(ToolInfo.Description);
        }

        return ExitCodes.Success;
    }
}
