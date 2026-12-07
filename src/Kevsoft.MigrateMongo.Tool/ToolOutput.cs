using System.Text.Json;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// Where one command's output goes. Messages and progress go to stdout, except with <c>--json</c>, where stdout carries
/// only JSON (the runner's events and the result), so messages and progress go to stderr.
/// </summary>
internal sealed class ToolOutput
{
    private readonly ToolEnvironment _environment;

    public ToolOutput(ToolEnvironment environment, bool json)
    {
        _environment = environment;
        Json = json;
        Out = json ? new ConsoleRenderer(environment.Error, false) : new ConsoleRenderer(environment.Output, environment.OutputColor);
        Progress = json ? Out : new ConsoleRenderer(environment.Output, environment.OutputColor);
    }

    public bool Json { get; }

    /// <summary>What the command reports.</summary>
    public ConsoleRenderer Out { get; }

    /// <summary>What happens on the way (building, publishing, the runner's versions).</summary>
    public ConsoleRenderer Progress { get; }

    /// <summary>The command's result, as the JSON result event <c>--json</c> ends with.</summary>
    public void Result(CommandResult result)
    {
        _environment.Output.WriteLine(JsonSerializer.Serialize(new RunnerEvent { Type = EventTypes.Result, Result = result }, ProtocolJsonContext.Default.RunnerEvent));
        _environment.Output.Flush();
    }

    /// <summary>
    /// Ends the command with <paramref name="message"/>: the JSON result with <c>--json</c>, otherwise a line of output.
    /// </summary>
    public void Done(string message, CommandResult result)
    {
        if (Json)
        {
            Result(result);
        }
        else
        {
            Out.Info(message);
        }
    }

    /// <summary>A failed command: the JSON result with <c>--json</c>, otherwise an error on stderr.</summary>
    public int Fail(int exitCode, string message)
    {
        if (Json)
        {
            Result(new CommandResult { ExitCode = exitCode, Message = message });
        }
        else
        {
            new ConsoleRenderer(_environment.Error, _environment.ErrorColor).Error(message);
        }

        return exitCode;
    }
}
