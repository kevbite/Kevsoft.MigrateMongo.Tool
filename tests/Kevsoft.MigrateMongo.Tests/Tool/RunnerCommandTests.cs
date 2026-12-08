using System.CommandLine;
using System.Text.Json;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

/// <summary>
/// The commands that run in a runner (<c>status</c>, <c>up</c>, <c>down</c>, <c>validate</c>, <c>mark</c>, ...), from
/// the command line as typed to the exit code and output, in a temporary folder: argument errors, config errors,
/// building the project, the handshake, and the runner protocol. <see cref="FakeProcesses"/> stands in for dotnet and
/// the runner, so nothing is built and no database is needed.
/// </summary>
public sealed class RunnerCommandTests : IDisposable
{
    private const string Config = """
        project: Migrations
        mongodb:
          url: mongodb://localhost:27017
          databaseName: shop
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mm-tool-" + Guid.NewGuid().ToString("N"), "shop");
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly FakeProcesses _processes = new();
    private readonly string _targetPath;

    public RunnerCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Migrations", "bin"));
        File.WriteAllText(Path.Combine(_root, "Migrations", "Migrations.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _targetPath = Path.Combine(_root, "Migrations", "bin", "Migrations.dll");
        File.WriteAllText(_targetPath, "");
        _processes.Properties["TargetPath"] = FakeProcesses.Ok(_targetPath + Environment.NewLine);
    }

    public void Dispose()
    {
        _output.Dispose();
        _error.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // Arguments, rejected before anything runs.

    [Theory]
    [InlineData("up", "--bogus")]
    [InlineData("down", "--bogus")]
    [InlineData("status", "--bogus")]
    [InlineData("validate", "--bogus")]
    [InlineData("mark", "20260101000001", "--applied", "--bogus")]
    [InlineData("validate", "20260101000001")]
    public async Task Unknown_options_and_arguments_are_errors(params string[] args)
    {
        await WriteConfig(Config);

        (await Tool(args)).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain($"Unrecognized command or argument '{args[^1]}'");
        _processes.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Use only one of --to, --count or --batch.", "down", "--to", "20260101000001", "--count", "2")]
    [InlineData("Use only one of --to, --count or --batch.", "down", "--count", "1", "--batch")]
    [InlineData("Use only one of --to, --count or --batch.", "down", "--to", "20260101000001", "--batch")]
    [InlineData("--count must be at least 1.", "down", "--count", "0")]
    [InlineData("Specify exactly one of --applied or --unapplied.", "mark", "20260101000001", "--applied", "--unapplied")]
    [InlineData("Specify exactly one of --applied or --unapplied.", "mark", "20260101000001")]
    [InlineData("Required argument 'id' missing for command: 'mark'.", "mark", "--applied")]
    // A value that isn't a number is an error, not a crash in the validators that read it.
    [InlineData("Cannot parse argument 'many' for option '--count'", "down", "--count", "many")]
    [InlineData("Cannot parse argument 'many' for option '--count'", "down", "--count", "many", "--batch")]
    [InlineData("Cannot parse argument 'lots' for option '--limit'", "history", "--limit", "lots")]
    [InlineData("Cannot parse argument 'lots' for option '--history'", "show", "20260101000001", "--history", "lots")]
    public async Task Conflicting_and_invalid_options_are_errors(string message, params string[] args)
    {
        await WriteConfig(Config);

        (await Tool(args)).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain(message);
        _processes.Calls.ShouldBeEmpty();
    }

    // The config.

    [Theory]
    [InlineData("status")]
    [InlineData("up")]
    [InlineData("down")]
    [InlineData("validate")]
    [InlineData("mark", "20260101000001", "--applied")]
    public async Task Without_a_config_each_command_says_how_to_make_one(params string[] args)
    {
        (await Tool(args)).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain($"No migrate-mongo.yaml found in {_root}. Run `migrate-mongo init` to create one, or pass --file.");
        _output.ToString().ShouldBeEmpty();
        _processes.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_json_an_error_is_the_result_on_stdout()
    {
        (await Tool("up", "--json")).ShouldBe(ExitCodes.Failure);

        var result = JsonSerializer.Deserialize(_output.ToString().Trim(), ProtocolJsonContext.Default.RunnerEvent)!;
        result.Type.ShouldBe(EventTypes.Result);
        result.Result!.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Result.Message.ShouldStartWith("No migrate-mongo.yaml found in");
        _error.ToString().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Config file 'other.yaml' was not found.", "status", "--file", "other.yaml")]
    [InlineData("Environment 'staging' is not defined under 'environments' in the config file.", "up", "--env", "staging")]
    public async Task A_missing_config_file_or_environment_is_an_error(string message, params string[] args)
    {
        await WriteConfig(Config);

        (await Tool(args)).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain(message);
        _processes.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("mongodb:\n  url: mongodb://localhost\n", "'project' is not set in")]
    [InlineData("project: Elsewhere\n", "Project '")]
    [InlineData("project: .\n", "No .csproj file found in '")]
    public async Task A_project_that_cant_be_found_is_an_error(string config, string message)
    {
        await WriteConfig(config);

        (await Tool("status")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain(message);
        _processes.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_project_folder_with_two_projects_is_an_error()
    {
        await WriteConfig(Config);
        await File.WriteAllTextAsync(Path.Combine(_root, "Migrations", "Other.csproj"), "<Project />", TestContext.Current.CancellationToken);

        (await Tool("status")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("More than one .csproj file found in");
        _error.ToString().ShouldContain("set 'project' to the file.");
    }

    [Fact]
    public async Task A_missing_scripts_folder_is_an_error()
    {
        await WriteConfig("scripts: db\nmongodb:\n  url: mongodb://localhost\n");

        (await Tool("up")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain($"The scripts folder '{Path.Combine(_root, "db")}' (scripts in {Path.Combine(_root, "migrate-mongo.yaml")}) was not found.");
        _processes.Calls.ShouldBeEmpty();
    }

    // --runner.

    [Fact]
    public async Task Runner_is_refused_for_scripts()
    {
        await WriteConfig("scripts: .\nmongodb:\n  url: mongodb://localhost\n");

        (await Tool("up", "--runner", "Migrations/bin/Migrations.dll")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("--runner is for C# projects: JavaScript migrations (scripts) always run with the tool itself.");
        _processes.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_runner_is_an_error()
    {
        await WriteConfig(Config);

        (await Tool("up", "--runner", "bundle/Migrations")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("Runner 'bundle/Migrations' was not found.");
        _processes.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_runner_dll_runs_with_dotnet_without_building()
    {
        await WriteConfig(Config);

        (await Tool("status", "--runner", "Migrations/bin/Migrations.dll")).ShouldBe(ExitCodes.Success);

        _processes.Calls.Select(c => (c.FileName, string.Join(' ', c.Arguments), c.WorkingDirectory)).ShouldBe(
        [
            (ProcessRunner.DotnetHost, $"{_targetPath} {ProtocolVersions.HandshakeArgument}", _root),
            (ProcessRunner.DotnetHost, $"{_targetPath} {ProtocolVersions.ProtocolArgument} 2", _root),
        ]);
    }

    [Fact]
    public async Task A_runner_executable_runs_itself()
    {
        await WriteConfig(Config);
        var bundle = Path.Combine(_root, "bundle", "Migrations");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        await File.WriteAllTextAsync(bundle, "", TestContext.Current.CancellationToken);

        (await Tool("status", "--runner", Path.Combine("bundle", "Migrations"))).ShouldBe(ExitCodes.Success);

        _processes.Calls.Select(c => (c.FileName, string.Join(' ', c.Arguments)))
            .ShouldBe([(bundle, ProtocolVersions.HandshakeArgument), (bundle, $"{ProtocolVersions.ProtocolArgument} 2")]);
    }

    // Building a C# project.

    [Fact]
    public async Task A_csharp_project_is_built_then_its_runner_runs()
    {
        await WriteConfig(Config);

        (await Tool("up")).ShouldBe(ExitCodes.Success);

        var project = Path.Combine(_root, "Migrations", "Migrations.csproj");
        _processes.Calls.Select(c => (c.FileName, c.Arguments[0], c.WorkingDirectory)).ShouldBe(
        [
            (ProcessRunner.DotnetHost, "build", _root),
            (ProcessRunner.DotnetHost, "msbuild", _root),
            (ProcessRunner.DotnetHost, _targetPath, _root),
            (ProcessRunner.DotnetHost, _targetPath, _root),
        ]);
        _processes.Calls[0].Arguments[1].ShouldBe(project);
        _processes.Calls[1].Arguments.ShouldBe(["msbuild", project, "-nologo", "-getProperty:TargetPath"]);
        _output.ToString().ShouldContain($"Built {Path.Combine("Migrations", "Migrations.csproj")}");
        _output.ToString().ShouldContain("Runner: Kevsoft.MigrateMongo 1.2.3 · MongoDB.Driver 3.5.0 · .NET 10.0.1 · protocol 2");
    }

    [Fact]
    public async Task No_build_skips_the_build()
    {
        await WriteConfig(Config);

        (await Tool("up", "--no-build")).ShouldBe(ExitCodes.Success);

        _processes.Calls.ShouldNotContain(c => c.IsDotnet("build"));
        _processes.Runners.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_build_shows_its_output_and_runs_nothing()
    {
        await WriteConfig(Config);
        _processes.Build = new ProcessResult(1, "Program.cs(3,1): error CS1002: ; expected", "");

        (await Tool("up")).ShouldBe(ExitCodes.BuildFailed);

        _error.ToString().ShouldContain("Program.cs(3,1): error CS1002: ; expected");
        _error.ToString().ShouldContain($"Building {Path.Combine("Migrations", "Migrations.csproj")} failed.");
        _processes.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_that_wasnt_built_is_an_error()
    {
        await WriteConfig(Config);
        File.Delete(_targetPath);

        (await Tool("up", "--no-build")).ShouldBe(ExitCodes.BuildFailed);

        _error.ToString().ShouldContain($"{_targetPath} doesn't exist. Build the project, or run without --no-build.");
        _processes.Runners.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_target_path_that_cant_be_read_is_an_error()
    {
        await WriteConfig(Config);
        _processes.Properties["TargetPath"] = FakeProcesses.Ok("\n");

        (await Tool("status")).ShouldBe(ExitCodes.BuildFailed);

        _error.ToString().ShouldContain("Couldn't determine the TargetPath of");
        _error.ToString().ShouldContain("set a single <TargetFramework>.");
    }

    // The handshake.

    [Fact]
    public async Task A_runner_that_doesnt_answer_the_handshake_is_an_error()
    {
        await WriteConfig(Config);
        _processes.Handshake = new ProcessResult(0, "Hello, World!\n", "");

        (await Tool("status")).ShouldBe(ExitCodes.ProtocolMismatch);

        _error.ToString().ShouldContain("The migrations project didn't respond to the migrate-mongo handshake.");
        _error.ToString().ShouldContain("Hello, World!");
        _processes.Runners.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_handshake_from_a_failed_runner_isnt_believed()
    {
        await WriteConfig(Config);
        _processes.Handshake = FakeProcesses.HandshakeWith([2]) with { ExitCode = 1 };

        (await Tool("status")).ShouldBe(ExitCodes.ProtocolMismatch);

        _processes.Runners.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new[] { 3, 4 }, "this tool supports protocol 1, 2. Update the tool: dotnet tool update Kevsoft.MigrateMongo.Tool")]
    [InlineData(new int[0], "this tool supports protocol 1, 2. Update the Kevsoft.MigrateMongo.Runner package in your migrations project.")]
    public async Task A_runner_with_no_protocol_in_common_says_what_to_update(int[] protocol, string message)
    {
        await WriteConfig(Config);
        _processes.Handshake = FakeProcesses.HandshakeWith(protocol);

        (await Tool("status")).ShouldBe(ExitCodes.ProtocolMismatch);

        _error.ToString().ShouldContain($"The runner uses Kevsoft.MigrateMongo 1.2.3 (protocol {string.Join(", ", protocol)}); {message}");
        _processes.Runners.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new[] { 1 }, 1)]
    [InlineData(new[] { 1, 2 }, 2)]
    [InlineData(new[] { 2, 3 }, 2)]
    public async Task The_newest_protocol_both_support_is_used(int[] protocol, int used)
    {
        await WriteConfig(Config);
        _processes.Handshake = FakeProcesses.HandshakeWith(protocol);

        (await Tool("status")).ShouldBe(ExitCodes.Success);

        _processes.Calls[^1].Arguments.TakeLast(2).ShouldBe([ProtocolVersions.ProtocolArgument, used.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        _processes.Runners[0].Request.Protocol.ShouldBe(used);
    }

    // The runner protocol.

    public static TheoryData<string[], CommandArguments> Requests() => new()
    {
        { ["up", "--to", "20260101000002", "--dry-run"], new CommandArguments { To = "20260101000002", DryRun = true } },
        { ["down", "--count", "2"], new CommandArguments { Count = 2 } },
        { ["down", "--batch", "--no-capture-statements"], new CommandArguments { Batch = true, NoCaptureStatements = true } },
        { ["status", "--check"], new CommandArguments { Check = true } },
        { ["validate"], new CommandArguments() },
        { ["mark", "20260101000001", "--applied"], new CommandArguments { Id = "20260101000001", Applied = true } },
        { ["mark", "20260101000001", "--unapplied"], new CommandArguments { Id = "20260101000001", Applied = false } },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task The_request_carries_the_command_its_arguments_and_the_config(string[] args, CommandArguments arguments)
    {
        await WriteConfig(Config);

        (await Tool(args)).ShouldBe(ExitCodes.Success);

        var request = _processes.Runners.ShouldHaveSingleItem().Request;
        request.Command.ShouldBe(args[0]);
        JsonSerializer.Serialize(request.Arguments, ProtocolJsonContext.Default.CommandArguments)
            .ShouldBe(JsonSerializer.Serialize(arguments, ProtocolJsonContext.Default.CommandArguments));
        request.Config.DatabaseName.ShouldBe("shop");
        request.Config.MongoUrl.ShouldBe("mongodb://localhost:27017");
        request.Config.Project.ShouldBe(Path.Combine(_root, "Migrations"));
        request.Tool.ShouldBe(ToolInfo.Description);
    }

    [Theory]
    [InlineData(ExitCodes.PendingMigrations)]
    [InlineData(ExitCodes.LockTimeout)]
    [InlineData(ExitCodes.ValidationFailed)]
    public async Task The_exit_code_is_the_runners_result_not_its_process_exit_code(int exitCode)
    {
        await WriteConfig(Config);
        // The runner process itself exits with 0.
        _processes.Runner = FakeProcesses.Reports(new CommandResult { ExitCode = exitCode, Message = "Something to report." });

        (await Tool("status", "--check")).ShouldBe(exitCode);

        _output.ToString().ShouldContain("Something to report.");
    }

    [Fact]
    public async Task Events_are_shown_as_they_arrive()
    {
        await WriteConfig(Config);
        _processes.Runner = FakeProcesses.Reports(
            new CommandResult { ExitCode = ExitCodes.Success, Applied = ["20260101000001"] },
            new RunnerEvent { Type = EventTypes.Log, Level = "warning", Message = "The orders collection is large." });

        (await Tool("up")).ShouldBe(ExitCodes.Success);

        _output.ToString().ShouldContain("warning: The orders collection is large.");
    }

    [Fact]
    public async Task What_isnt_an_event_and_the_runners_stderr_go_to_stderr()
    {
        await WriteConfig(Config);
        _processes.Runner = async runner =>
        {
            await runner.ReadLineAsync();
            runner.Write("Console.WriteLine from a migration");
            runner.Write("{ not an event");
            runner.WriteError("Unhandled exception in a background thread");
            runner.Write(new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = ExitCodes.Success } });
            return 0;
        };

        (await Tool("up")).ShouldBe(ExitCodes.Success);

        _error.ToString().ShouldContain("Console.WriteLine from a migration");
        _error.ToString().ShouldContain("{ not an event");
        _error.ToString().ShouldContain("Unhandled exception in a background thread");
        _output.ToString().ShouldNotContain("Console.WriteLine from a migration");
    }

    [Fact]
    public async Task With_json_stdout_is_the_runners_events_as_they_were_sent()
    {
        await WriteConfig(Config);
        var log = new RunnerEvent { Type = EventTypes.Log, Level = "info", Message = "Applying" };
        var result = new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = ExitCodes.PendingMigrations, Message = "1 pending" } };
        _processes.Runner = async runner =>
        {
            await runner.ReadLineAsync();
            runner.Write(log);
            runner.Write("not JSON");
            runner.Write(result);
            return 0;
        };

        (await Tool("status", "--json")).ShouldBe(ExitCodes.PendingMigrations);

        _output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ShouldBe(
        [
            JsonSerializer.Serialize(log, ProtocolJsonContext.Default.RunnerEvent),
            JsonSerializer.Serialize(result, ProtocolJsonContext.Default.RunnerEvent),
        ]);
        _error.ToString().ShouldContain("Runner: Kevsoft.MigrateMongo 1.2.3");
        _error.ToString().ShouldContain("not JSON");
    }

    [Fact]
    public async Task A_runner_that_exits_without_a_result_is_an_error()
    {
        await WriteConfig(Config);
        _processes.Runner = async runner =>
        {
            await runner.ReadLineAsync();
            runner.WriteError("Segmentation fault");
            return 139;
        };

        (await Tool("up")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("The runner exited unexpectedly with code 139 without reporting a result.");
        _error.ToString().ShouldContain("Segmentation fault");
    }

    [Fact]
    public async Task Cancelling_asks_the_runner_to_stop()
    {
        await WriteConfig(Config);
        var running = new TaskCompletionSource();
        _processes.Runner = async runner =>
        {
            await runner.ReadLineAsync();
            running.SetResult();
            var control = await runner.ReadLineAsync();
            runner.Write(new RunnerEvent { Type = EventTypes.Result, Result = new CommandResult { ExitCode = ExitCodes.Failure, Message = $"Stopped: {control}" } });
            return 1;
        };
        using var cancellation = new CancellationTokenSource();

        var run = Tool(cancellation.Token, "up");
        await running.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        (await run).ShouldBe(ExitCodes.Failure);
        _processes.Runners[0].Received[1].ShouldBe("""{"type":"cancel"}""");
        _output.ToString().ShouldContain("Cancelling…");
        _output.ToString().ShouldContain("""Stopped: {"type":"cancel"}""");
    }

    // Scripts.

    [Fact]
    public async Task Scripts_run_in_the_tool_itself_with_nothing_to_build()
    {
        await WriteConfig("scripts: .\nmongodb:\n  url: mongodb://localhost:27017\n  databaseName: shop\n");

        (await Tool("up")).ShouldBe(ExitCodes.Success);

        _processes.Calls.Count.ShouldBe(2);
        _processes.Calls.ShouldAllBe(c => c.FileName == Environment.ProcessPath);
        _processes.Calls[0].Arguments[^1].ShouldBe(ProtocolVersions.HandshakeArgument);
        _processes.Calls[1].Arguments.TakeLast(2).ShouldBe([ProtocolVersions.ProtocolArgument, "2"]);
        _processes.Runners[0].Request.Config.Scripts.ShouldBe(_root);
    }

    private Task<int> Tool(params string[] args) => Tool(TestContext.Current.CancellationToken, args);

    private async Task<int> Tool(CancellationToken cancellationToken, params string[] args)
    {
        var environment = new ToolEnvironment
        {
            WorkingDirectory = _root,
            // The runner's stderr arrives on another thread.
            Output = TextWriter.Synchronized(_output),
            Error = TextWriter.Synchronized(_error),
            Processes = _processes,
            TargetFramework = _ => Task.FromResult("net10.0"),
        };
        var root = MigrateMongoCli.Create("test", includeToolCommands: true, (invocation, ct) => new ToolCommands(environment).RunAsync(invocation, ct));
        return await root.Parse(args).InvokeAsync(
            new InvocationConfiguration { Output = environment.Output, Error = environment.Error, ProcessTerminationTimeout = null },
            cancellationToken);
    }

    private Task WriteConfig(string yaml) =>
        File.WriteAllTextAsync(Path.Combine(_root, "migrate-mongo.yaml"), yaml, TestContext.Current.CancellationToken);
}
