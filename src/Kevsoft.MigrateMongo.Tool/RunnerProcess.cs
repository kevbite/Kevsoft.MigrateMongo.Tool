using System.Globalization;
using System.Text.Json;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// Talking to a runner process (a C# project's own runner, a bundle, or the tool itself for scripts): the handshake
/// that tells its versions, and the JSON-lines protocol a command runs over.
/// </summary>
internal sealed class RunnerProcess(ToolEnvironment environment, ToolOutput output)
{
    public static async Task<HandshakeInfo> HandshakeAsync(string fileName, string[] prefix, string workingDir, CancellationToken cancellationToken)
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

    public async Task<int> RunAsync(
        string fileName,
        string[] prefix,
        int protocol,
        RunnerRequest request,
        string workingDir,
        CancellationToken cancellationToken)
    {
        var info = ProcessRunner.StartInfo(fileName, [.. prefix, ProtocolVersions.ProtocolArgument, protocol.ToString(CultureInfo.InvariantCulture)], workingDir);
        info.RedirectStandardInput = true;

        using var process = ProcessRunner.Start(info);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                environment.Error.WriteLine(e.Data);
            }
        };
        process.BeginErrorReadLine();

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJsonContext.Default.RunnerRequest));
        await process.StandardInput.FlushAsync(CancellationToken.None);

        await using var registration = cancellationToken.Register(() =>
        {
            try
            {
                output.Progress.Muted("Cancelling…");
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
                await environment.Error.WriteLineAsync(line);
                continue;
            }

            if (runnerEvent.Type == EventTypes.Result)
            {
                result = runnerEvent.Result;
            }

            if (output.Json)
            {
                await environment.Output.WriteLineAsync(line);
                await environment.Output.FlushAsync(CancellationToken.None);
            }
            else
            {
                output.Out.Render(runnerEvent);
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
}
