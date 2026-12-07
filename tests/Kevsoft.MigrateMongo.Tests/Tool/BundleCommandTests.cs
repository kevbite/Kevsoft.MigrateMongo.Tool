using System.CommandLine;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

/// <summary>
/// <c>bundle</c>, from the command line to the exit code, output and files, in a temporary folder.
/// <see cref="FakeProcesses"/> stands in for <c>dotnet publish</c> (writing the executable it would) and the bundle's
/// handshake.
/// </summary>
public sealed class BundleCommandTests : IDisposable
{
    // The connection variable isn't set: bundle doesn't connect, so it doesn't need it.
    private const string Config = """
        project: Migrations
        mongodb:
          url: ${SHOP_MONGODB_URL}
          databaseName: shop
        """;

    private static readonly string ThisMachine = RuntimeInformation.RuntimeIdentifier;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mm-tool-" + Guid.NewGuid().ToString("N"), "shop");
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly FakeProcesses _processes = new();
    private readonly string _project;

    public BundleCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Migrations"));
        _project = Path.Combine(_root, "Migrations", "Migrations.csproj");
        File.WriteAllText(_project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(_root, "migrate-mongo.yaml"), Config);
        _processes.Properties["AssemblyName"] = FakeProcesses.Ok("Shop.Migrations\n");
        _processes.Publish = Publish(writeExecutable: true);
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

    [Fact]
    public async Task Publishes_a_single_file_for_this_machine_with_the_config_beside_it_and_checks_it_runs()
    {
        (await Tool("bundle")).ShouldBe(ExitCodes.Success, _error.ToString());

        var bundle = Path.Combine(_root, "bundle");
        var executable = Path.Combine(bundle, Executable("Shop.Migrations", ThisMachine));
        _processes.Calls.Select(c => (c.FileName, c.Arguments[0])).ShouldBe(
        [
            (ProcessRunner.DotnetHost, "msbuild"),
            (ProcessRunner.DotnetHost, "publish"),
            (executable, ProtocolVersions.HandshakeArgument),
        ]);
        _processes.Calls[0].Arguments.ShouldBe(["msbuild", _project, "-nologo", "-getProperty:AssemblyName"]);
        _processes.Calls[1].Arguments.ShouldBe(
        [
            "publish", _project, "-c", "Release", "-r", ThisMachine, "--self-contained", "true",
            "-p:PublishSingleFile=true", "-p:DebugType=embedded", "-o", bundle, "-nologo", "-v", "q", "-clp:NoSummary",
        ]);
        _processes.Calls[1].WorkingDirectory.ShouldBe(_root);
        _processes.Calls[2].WorkingDirectory.ShouldBe(bundle);

        (await File.ReadAllTextAsync(Path.Combine(bundle, "migrate-mongo.yaml"), TestContext.Current.CancellationToken)).ShouldBe(Config);
        var output = _output.ToString();
        output.ShouldContain($"Publishing {Path.Combine("Migrations", "Migrations.csproj")} for {ThisMachine}…");
        output.ShouldContain("Bundle: Kevsoft.MigrateMongo 1.2.3 · MongoDB.Driver 3.5.0 · .NET 10.0.1");
        output.ShouldContain($"Created {Path.Combine("bundle", Executable("Shop.Migrations", ThisMachine))} ({ThisMachine}, 0.0 MB) and {Path.Combine("bundle", "migrate-mongo.yaml")}");
        _error.ToString().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("win-x86")]
    [InlineData("linux-musl-arm")]
    public async Task A_bundle_for_another_platform_isnt_run(string runtime)
    {
        Assert.SkipWhen(runtime == ThisMachine, "This machine is that platform.");

        (await Tool("bundle", "-r", runtime, "-o", "out/other")).ShouldBe(ExitCodes.Success, _error.ToString());

        var executable = Path.Combine(_root, "out", "other", Executable("Shop.Migrations", runtime));
        File.Exists(executable).ShouldBeTrue();
        _processes.Calls.ShouldNotContain(c => c.Arguments.Contains(ProtocolVersions.HandshakeArgument));
        _processes.Calls[1].Arguments.ShouldContain(runtime);
        File.Exists(Path.Combine(_root, "out", "other", "migrate-mongo.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task With_json_the_result_names_the_executable()
    {
        (await Tool("bundle", "--json")).ShouldBe(ExitCodes.Success, _error.ToString());

        var result = JsonSerializer.Deserialize(_output.ToString().Trim(), ProtocolJsonContext.Default.RunnerEvent)!;
        result.Type.ShouldBe(EventTypes.Result);
        result.Result!.ExitCode.ShouldBe(ExitCodes.Success);
        result.Result.Message.ShouldBe(Path.Combine(_root, "bundle", Executable("Shop.Migrations", ThisMachine)));
        _error.ToString().ShouldContain("Publishing");
    }

    [Fact]
    public async Task A_config_already_in_the_output_folder_is_left_alone()
    {
        (await Tool("bundle", "-o", ".")).ShouldBe(ExitCodes.Success, _error.ToString());

        File.Exists(Path.Combine(_root, Executable("Shop.Migrations", ThisMachine))).ShouldBeTrue();
        (await File.ReadAllTextAsync(Path.Combine(_root, "migrate-mongo.yaml"), TestContext.Current.CancellationToken)).ShouldBe(Config);
    }

    [Fact]
    public async Task Scripts_have_nothing_to_bundle()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "migrate-mongo.yaml"), "scripts: .\n", TestContext.Current.CancellationToken);

        (await Tool("bundle")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("There's nothing to bundle: JavaScript migrations run with the tool itself, including its -bundle Docker image.");
        _processes.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_project_with_no_assembly_name_is_an_error()
    {
        _processes.Properties.Clear();

        (await Tool("bundle")).ShouldBe(ExitCodes.BuildFailed);

        _error.ToString().ShouldContain($"Couldn't determine the AssemblyName of {_project}.");
        _processes.Calls.ShouldNotContain(c => c.IsDotnet("publish"));
    }

    [Fact]
    public async Task A_failed_publish_shows_its_output()
    {
        _processes.Publish = _ => new ProcessResult(1, "Program.cs(3,1): error CS1002: ; expected", "NETSDK1047: Assets file has no target for linux-x64");

        (await Tool("bundle", "-r", "linux-x64")).ShouldBe(ExitCodes.BuildFailed);

        var error = _error.ToString();
        error.ShouldContain("Program.cs(3,1): error CS1002: ; expected");
        error.ShouldContain("NETSDK1047: Assets file has no target for linux-x64");
        error.ShouldContain($"Publishing {Path.Combine("Migrations", "Migrations.csproj")} for linux-x64 failed.");
        File.Exists(Path.Combine(_root, "bundle", "migrate-mongo.yaml")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_publish_without_an_executable_asks_whether_the_project_is_an_exe()
    {
        _processes.Publish = Publish(writeExecutable: false);

        (await Tool("bundle")).ShouldBe(ExitCodes.BuildFailed);

        _error.ToString().ShouldContain(
            $"Publishing succeeded but {Path.Combine("bundle", Executable("Shop.Migrations", ThisMachine))} wasn't created. Is the project an Exe (<OutputType>Exe</OutputType>)?");
    }

    [Fact]
    public async Task A_bundle_that_isnt_a_runner_is_an_error()
    {
        _processes.Handshake = new ProcessResult(0, "Hello, World!\n", "");

        (await Tool("bundle")).ShouldBe(ExitCodes.ProtocolMismatch);

        _error.ToString().ShouldContain("The migrations project didn't respond to the migrate-mongo handshake.");
    }

    [Fact]
    public async Task Without_a_config_there_is_nothing_to_bundle()
    {
        File.Delete(Path.Combine(_root, "migrate-mongo.yaml"));

        (await Tool("bundle")).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("No migrate-mongo.yaml found in");
        _processes.Calls.ShouldBeEmpty();
    }

    private static string Executable(string assemblyName, string runtime) =>
        assemblyName + (runtime.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ".exe" : "");

    /// <summary>What <c>dotnet publish</c> does: writes the executable to the output folder, or not.</summary>
    private static Func<IReadOnlyList<string>, ProcessResult> Publish(bool writeExecutable) => arguments =>
    {
        var output = arguments[arguments.ToList().IndexOf("-o") + 1];
        var runtime = arguments[arguments.ToList().IndexOf("-r") + 1];
        Directory.CreateDirectory(output);
        if (writeExecutable)
        {
            File.WriteAllText(Path.Combine(output, Executable("Shop.Migrations", runtime)), "MZ");
        }

        return FakeProcesses.Ok();
    };

    private async Task<int> Tool(params string[] args)
    {
        var environment = new ToolEnvironment
        {
            WorkingDirectory = _root,
            Output = _output,
            Error = _error,
            Processes = _processes,
            TargetFramework = _ => Task.FromResult("net10.0"),
        };
        var root = MigrateMongoCli.Create("test", includeToolCommands: true, (invocation, ct) => new ToolCommands(environment).RunAsync(invocation, ct));
        return await root.Parse(args).InvokeAsync(
            new InvocationConfiguration { Output = _output, Error = _error, ProcessTerminationTimeout = null },
            TestContext.Current.CancellationToken);
    }
}
