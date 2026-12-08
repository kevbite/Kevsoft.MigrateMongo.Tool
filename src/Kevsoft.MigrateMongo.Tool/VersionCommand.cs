using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary><c>version</c>: the tool's version, platform and runtime, and the MongoDB.Driver it carries.</summary>
internal sealed class VersionCommand(ToolEnvironment environment, ToolOutput output)
{
    public int Run()
    {
        if (output.Json)
        {
            output.Result(new CommandResult { ExitCode = 0, Message = ToolInfo.VersionText });
        }
        else
        {
            environment.Output.WriteLine(ToolInfo.VersionText);
        }

        return ExitCodes.Success;
    }
}
