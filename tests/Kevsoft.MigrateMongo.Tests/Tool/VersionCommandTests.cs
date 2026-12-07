using System.Diagnostics;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

public sealed class VersionCommandTests
{
    [Fact]
    public async Task The_tool_built_for_the_jit_says_which_runtime_it_runs_on()
    {
        // The tool as built here, with its own runtimeconfig.json: like every build of it, that turns off
        // RuntimeFeature.IsDynamicCodeSupported (as PublishAot does) although it runs on the JIT.
        var tool = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "migrate-mongo.exe" : "migrate-mongo");
        var start = new ProcessStartInfo(tool, "version") { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start).ShouldNotBeNull();

        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        process.ExitCode.ShouldBe(0, await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
        // The tool rolls forward to the newest runtime installed, which needn't be the one running the tests.
        // The driver is the one it loads; here, the tests' (MongoDriverVersion), not the one the tool ships with.
        output.Trim().ShouldMatch(@"^migrate-mongo/\S+ \(\S+; \.NET \d+\.\d+\.\d+\) MongoDB\.Driver/\d+\.\d+\.\d+$");
    }
}
