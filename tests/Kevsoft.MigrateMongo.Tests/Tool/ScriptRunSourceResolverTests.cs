using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tests.Engine;
using Kevsoft.MigrateMongo.Tests.Scripting;
using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

public sealed class ScriptRunSourceResolverTests : IDisposable
{
    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_scripts_project_runs_its_scripts()
    {
        var source = new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Scripts = _folder.Root });

        source.Source.ShouldBeOfType<ScriptMigrationSource>().Root.ShouldBe(_folder.Root);
        source.NothingFoundMessage.ShouldBe(
            $"No migrations or collection definitions were found in {_folder.Root}. Add scripts to its migrations/ and " +
            "collections/ folders, e.g. with 'migrate-mongo create <name>'.");
    }

    [Fact]
    public void A_csharp_project_is_refused()
    {
        Should.Throw<ConfigException>(() => new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Project = "Migrations" }))
            .Message.ShouldStartWith("The config doesn't set 'scripts'.");
        Should.Throw<ConfigException>(() => new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Project = "Migrations", Scripts = _folder.Root }))
            .Message.ShouldBe("Set either 'project' (C# migrations) or 'scripts' (JavaScript or TypeScript migrations), not both.");
    }

    [Fact]
    public async Task The_tool_runner_warns_about_an_empty_scripts_folder()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://[", DatabaseName = "app", Scripts = _folder.Root };
        var sink = new RecordingSink();

        await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            new MigrateMongoRunnerOptions { SourceResolver = new ScriptRunSourceResolver() }, null, sink, TestContext.Current.CancellationToken);

        sink.Events.ShouldContain(e => e.Type == EventTypes.Log && e.Level == "warning" && e.Message!.StartsWith("No migrations or collection definitions were found in "));
    }

    [Fact]
    public async Task An_empty_scripts_setting_ends_in_a_failed_result()
    {
        var sink = new RecordingSink();

        var result = await RunUpAsync("", sink);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message.ShouldStartWith("ArgumentException: ");
        sink.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_scripts_folder_ends_in_a_failed_result()
    {
        var missing = Path.Combine(_folder.Root, "missing");

        var result = await RunUpAsync(missing, new RecordingSink());

        (result.ExitCode, result.Message).ShouldBe((ExitCodes.Failure, $"The scripts folder '{missing}' was not found."));
    }

    [Fact]
    public async Task An_unreadable_script_ends_in_a_failed_result()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only.");
            return;
        }

        _folder.Write("migrations/20260101000000-locked.js", "export async function up(db) {}");
        var file = Path.Combine(_folder.Root, "migrations", "20260101000000-locked.js");
        File.SetUnixFileMode(file, UnixFileMode.None);
        Assert.SkipWhen(CanRead(file), "This user can read any file.");

        var result = await RunUpAsync(_folder.Root, new RecordingSink());

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message.ShouldStartWith("UnauthorizedAccessException: ");
        result.Message.ShouldContain("20260101000000-locked.js");
    }

    /// <summary>What the tool's runner does with a protocol request, up to the result event it writes.</summary>
    private static Task<CommandResult> RunUpAsync(string scripts, RecordingSink sink) =>
        MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app", Scripts = scripts },
            null, new MigrateMongoRunnerOptions { SourceResolver = new ScriptRunSourceResolver() }, null, sink, TestContext.Current.CancellationToken);

    private static bool CanRead(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
