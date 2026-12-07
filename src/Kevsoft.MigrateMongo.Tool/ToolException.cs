namespace Kevsoft.MigrateMongo.Tool;

/// <summary>A command that can't go on, with the exit code and message the tool ends with.</summary>
internal sealed class ToolException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}
