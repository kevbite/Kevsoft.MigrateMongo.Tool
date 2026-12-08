using Kevsoft.MigrateMongo.Cli;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// What the tool's commands take from the machine they run on: the working directory, the clock, the console, the
/// programs they run (dotnet and runners) and the target framework for a new C# project. <see cref="ForProcess"/> is
/// this process's; tests make their own.
/// </summary>
internal sealed class ToolEnvironment
{
    public required string WorkingDirectory { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Runs dotnet and runners.</summary>
    public IProcessHost Processes { get; init; } = ProcessRunner.Host;

    /// <summary>Standard output.</summary>
    public TextWriter Output { get; init; } = TextWriter.Null;

    /// <summary>Standard error.</summary>
    public TextWriter Error { get; init; } = TextWriter.Null;

    public bool OutputColor { get; init; }

    public bool ErrorColor { get; init; }

    /// <summary>The target framework <c>init</c> gives a new C# project.</summary>
    public required Func<CancellationToken, Task<string>> TargetFramework { get; init; }

    public static ToolEnvironment ForProcess(string workingDirectory) => new()
    {
        WorkingDirectory = workingDirectory,
        Output = Console.Out,
        Error = Console.Error,
        OutputColor = ConsoleRenderer.UseColor(Console.IsOutputRedirected),
        ErrorColor = ConsoleRenderer.UseColor(Console.IsErrorRedirected),
        TargetFramework = cancellationToken => DotnetCli.SdkTargetFrameworkAsync(workingDirectory, cancellationToken),
    };

    /// <summary>A path as the user would write it, relative to the working directory.</summary>
    public string Relative(string path) => Path.GetRelativePath(WorkingDirectory, path);
}
