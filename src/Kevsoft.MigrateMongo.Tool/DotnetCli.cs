using System.Globalization;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>What the tool asks the dotnet CLI: building a C# migrations project, its properties, and the SDK's version.</summary>
internal sealed class DotnetCli(ToolEnvironment environment, ToolOutput output)
{
    public async Task BuildAsync(string projectFile, string workingDir, CancellationToken cancellationToken)
    {
        var started = environment.Time.GetTimestamp();
        var result = await environment.Processes.RunAsync(
            ProcessRunner.DotnetHost,
            ["build", projectFile, "-nologo", "-v", "q", "-clp:NoSummary"],
            workingDir,
            cancellationToken);
        if (result.ExitCode != 0)
        {
            await environment.Error.WriteLineAsync(result.StandardOutput.Trim());
            await environment.Error.WriteLineAsync(result.StandardError.Trim());
            throw new ToolException(ExitCodes.BuildFailed, $"Building {environment.Relative(projectFile)} failed.");
        }

        output.Progress.Muted(
            $"Built {environment.Relative(projectFile)} ({environment.Time.GetElapsedTime(started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s)");
    }

    public async Task<string> GetTargetPathAsync(string projectFile, string workingDir, CancellationToken cancellationToken)
    {
        var targetPath = await GetProjectPropertyAsync(projectFile, "TargetPath", workingDir, cancellationToken);
        if (!File.Exists(targetPath))
        {
            throw new ToolException(ExitCodes.BuildFailed, $"{targetPath} doesn't exist. Build the project, or run without --no-build.");
        }

        return targetPath;
    }

    public async Task<string> GetProjectPropertyAsync(string projectFile, string property, string workingDir, CancellationToken cancellationToken)
    {
        var result = await environment.Processes.RunAsync(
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

    /// <summary>The installed SDK's target framework (<c>net11.0</c>), or <c>net10.0</c> when it can't be told.</summary>
    public static async Task<string> SdkTargetFrameworkAsync(string workingDirectory, CancellationToken cancellationToken)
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
}
