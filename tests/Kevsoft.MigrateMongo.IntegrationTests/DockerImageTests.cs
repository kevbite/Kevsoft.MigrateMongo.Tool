using System.Runtime.InteropServices;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.IntegrationTests;

/// <summary>
/// The <c>ghcr.io/kevbite/migrate-mongo</c> images. CI builds them from the AOT binaries and sets
/// <c>MIGRATE_MONGO_TEST_TOOL_IMAGE</c> / <c>MIGRATE_MONGO_TEST_BUNDLE_IMAGE</c>; locally the tests skip unless those are set.
/// </summary>
/// <remarks>
/// Both images run as a non-root user (app, UID 1654). The tool image's tests run it as the user running the tests, an
/// arbitrary UID the image doesn't know, as the docs say to on Linux; the bundle image's run it as its own user, on a
/// mounted folder owned by the user running the tests.
/// </remarks>
public sealed class DockerImageTests(IntegrationEnvironment environment)
{
    private const string UrlVariable = "MIGRATE_MONGO_IT_URL";
    private const string ImageUser = "1654";
    private static readonly string[] AppliedIds = ["20260101000001", "20260101000002", "20260101000003"];

    [Theory]
    [InlineData("MIGRATE_MONGO_TEST_TOOL_IMAGE")]
    [InlineData("MIGRATE_MONGO_TEST_BUNDLE_IMAGE")]
    public async Task Images_run_as_a_non_root_user_with_a_home_any_user_can_write(string variable)
    {
        var image = ImageOrSkip(variable);

        var inspect = await ProcessHelper.RunAsync("docker", ["image", "inspect", image, "--format", "{{.Config.User}}{{range .Config.Env}}|{{.}}{{end}}"],
            environment.RepositoryRoot, null, TimeSpan.FromMinutes(1));

        inspect.ExitCode.ShouldBe(0, inspect.ToString());
        var config = inspect.Output.Trim().Split('|');
        config[0].ShouldBe(ImageUser, "The image must name a non-root user, by number so a platform that refuses root can check it.");
        config.ShouldContain("HOME=/tmp", "Any UID given with --user needs a writable HOME for the .NET CLI and NuGet.");
    }

    [Fact]
    public async Task Tool_image_builds_and_runs_a_migrations_project()
    {
        var image = ImageOrSkip("MIGRATE_MONGO_TEST_TOOL_IMAGE");
        await using var workspace = CreateWorkspace();
        // Inside the container the feed is mounted at /feed, and the image's SDK is used rather than the repo's pinned one.
        File.WriteAllText(workspace.PathOf("nuget.config"), File.ReadAllText(workspace.PathOf("nuget.config")).Replace(environment.PackageFeed, "/feed"));
        File.Delete(workspace.PathOf("global.json"));

        var run = await DockerRunAsync(image, workspace, ["-v", $"{environment.PackageFeed}:/feed:ro"], "up");

        run.ExitCode.ShouldBe(0, run.ToString());
        run.Output.ShouldContain("✔ 20260101000003");
        AppliedIds.ShouldBe(workspace.Find("_migrations").Select(s => s["_id"].AsString));
        // The build output is in the mounted folder, owned by the user the container ran as.
        if (OperatingSystem.IsLinux())
        {
            (await OwnerAsync(workspace, "BasicMigrations/obj")).ShouldBe(await IdAsync(workspace, "-u"));
            (await OwnerAsync(workspace, "BasicMigrations/bin")).ShouldBe(await IdAsync(workspace, "-u"));
        }
    }

    [Fact]
    public async Task Tool_image_builds_a_project_as_its_own_user_in_a_folder_it_can_write()
    {
        var image = ImageOrSkip("MIGRATE_MONGO_TEST_TOOL_IMAGE");
        await using var workspace = CreateWorkspace();
        File.WriteAllText(workspace.PathOf("nuget.config"), File.ReadAllText(workspace.PathOf("nuget.config")).Replace(environment.PackageFeed, "/feed"));
        File.Delete(workspace.PathOf("global.json"));
        string[] feed = ["-v", $"{environment.PackageFeed}:/feed:ro"];
        // A folder owned by another user that the image's user can write to, as Docker Desktop's mounts are.
        if (OperatingSystem.IsLinux())
        {
            (await ProcessHelper.RunAsync("chmod", ["-R", "a+rwX", workspace.Directory], workspace.Directory, null, TimeSpan.FromMinutes(1))).ExitCode.ShouldBe(0);
        }

        try
        {
            var run = await DockerRunAsync(image, workspace, feed, RunAs.ImageUser, "up");

            run.ExitCode.ShouldBe(0, run.ToString());
            run.Output.ShouldContain("✔ 20260101000003");
            AppliedIds.ShouldBe(workspace.Find("_migrations").Select(s => s["_id"].AsString));
            if (OperatingSystem.IsLinux())
            {
                (await OwnerAsync(workspace, "BasicMigrations/obj")).ShouldBe(ImageUser);
            }
        }
        finally
        {
            // Let the user running the tests delete what the image's user wrote.
            await ProcessHelper.RunAsync("docker", ["run", "--rm", "--entrypoint", "chmod", "-v", $"{workspace.Directory}:/src", image, "-R", "a+rwX", "/src"],
                workspace.Directory, null, TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task Tool_image_applies_and_reports_collection_definitions()
    {
        var image = ImageOrSkip("MIGRATE_MONGO_TEST_TOOL_IMAGE");
        await using var workspace = CreateWorkspace("CollectionMigrations");
        File.WriteAllText(workspace.PathOf("nuget.config"), File.ReadAllText(workspace.PathOf("nuget.config")).Replace(environment.PackageFeed, "/feed"));
        File.Delete(workspace.PathOf("global.json"));
        string[] feed = ["-v", $"{environment.PackageFeed}:/feed:ro"];

        // The AOT tool reads the runner's collection events and results, and writes them as text and as JSON.
        var up = await DockerRunAsync(image, workspace, feed, "up");
        up.ExitCode.ShouldBe(0, up.ToString());
        up.Output.ShouldContain("⟳ orders");
        up.Output.ShouldContain("+ create   companyId_1_createdAt_-1   { companyId: 1, createdAt: -1 }");
        up.Output.ShouldContain("Applied 1 migration(s) in batch 1 and changed 2 collection(s).");
        workspace.Database.GetCollection<MongoDB.Bson.BsonDocument>("orders").Indexes.List(TestContext.Current.CancellationToken).ToList(cancellationToken: TestContext.Current.CancellationToken).Count.ShouldBe(8);

        var status = await DockerRunAsync(image, workspace, feed, "status", "--check", "--no-build");
        status.ExitCode.ShouldBe(0, status.ToString());
        status.Output.ShouldContain(" orders      in sync");

        var show = await DockerRunAsync(image, workspace, feed, "show", "orders", "--no-build");
        show.ExitCode.ShouldBe(0, show.ToString());
        show.Output.ShouldContain("orders (collection)");
        show.Output.ShouldContain("customer_ci               { customer: 1 }  collation");

        var plan = await DockerRunAsync(image, workspace, feed, "plan", "--json", "--no-build");
        plan.ExitCode.ShouldBe(0, plan.ToString());
        var result = System.Text.Json.JsonElement.Parse(plan.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]).GetProperty("result");
        result.GetProperty("collections").EnumerateArray()
            .Select(c => (c.GetProperty("name").GetString(), c.GetProperty("state").GetString()))
            .ShouldBe([("customers", "inSync"), ("orders", "inSync")]);
    }

    [Fact]
    public async Task Bundle_image_drives_a_bundle_through_the_tool()
    {
        var image = ImageOrSkip("MIGRATE_MONGO_TEST_BUNDLE_IMAGE");
        await using var workspace = CreateWorkspace();
        var runtimeIdentifier = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        var bundle = await workspace.RunAsync(["bundle", "-r", runtimeIdentifier, "-o", "out"], new Dictionary<string, string?> { [UrlVariable] = environment.MongoUrl });
        bundle.ExitCode.ShouldBe(0, bundle.ToString());

        var run = await DockerRunAsync(image, workspace, [], RunAs.ImageUser, "up", "--runner", "out/BasicMigrations");

        run.ExitCode.ShouldBe(0, run.ToString());
        run.Output.ShouldContain("✔ 20260101000003");
        AppliedIds.ShouldBe(workspace.Find("_migrations").Select(s => s["_id"].AsString));
    }

    [Fact]
    public async Task Bundle_image_runs_javascript_migrations_without_dotnet() =>
        await RunsJavaScriptMigrationsAsync(ImageOrSkip("MIGRATE_MONGO_TEST_BUNDLE_IMAGE"), RunAs.ImageUser);

    [Fact]
    public async Task Bundle_image_runs_typescript_migrations_without_dotnet_or_node() =>
        await RunsTypeScriptMigrationsAsync(ImageOrSkip("MIGRATE_MONGO_TEST_BUNDLE_IMAGE"), RunAs.ImageUser);

    [Fact]
    public async Task Tool_image_runs_javascript_migrations() =>
        await RunsJavaScriptMigrationsAsync(ImageOrSkip("MIGRATE_MONGO_TEST_TOOL_IMAGE"), RunAs.CurrentUser);

    [Fact]
    public async Task Tool_image_runs_typescript_migrations() =>
        await RunsTypeScriptMigrationsAsync(ImageOrSkip("MIGRATE_MONGO_TEST_TOOL_IMAGE"), RunAs.CurrentUser);

    [Fact]
    public async Task Bundle_image_asks_for_a_runner_as_it_cant_build_the_project()
    {
        var image = ImageOrSkip("MIGRATE_MONGO_TEST_BUNDLE_IMAGE");
        await using var workspace = CreateWorkspace();

        var run = await DockerRunAsync(image, workspace, [], RunAs.ImageUser, "up");

        run.ExitCode.ShouldBe(1, run.ToString());
        run.Error.ShouldContain("Couldn't run dotnet");
        run.Error.ShouldContain("pass --runner with a bundle made by `migrate-mongo bundle`");
        workspace.CollectionNames().ShouldBeEmpty();
    }

    private async Task RunsJavaScriptMigrationsAsync(string image, RunAs runAs)
    {
        await using var workspace = CreateScriptsWorkspace("ScriptMigrations");

        var up = await DockerRunAsync(image, workspace, [], runAs, "up");

        up.ExitCode.ShouldBe(0, up.ToString());
        up.Output.ShouldContain("✔ 20260201000003 normalise-emails");
        up.Output.ShouldContain("Applied 3 migration(s) in batch 1 and changed 2 collection(s).");
        workspace.Find("_migrations").Select(s => s["_id"].AsString).ShouldBe(["20260201000001", "20260201000002", "20260201000003"]);
        workspace.Find("users").Select(u => u["email"].AsString).Order().ShouldBe(["ann@example.com", "bob@example.com", "cat@example.com"]);

        var down = await DockerRunAsync(image, workspace, [], runAs, "down", "--batch");

        down.ExitCode.ShouldBe(0, down.ToString());
        workspace.Find("_migrations").ShouldBeEmpty();
    }

    /// <summary>
    /// TypeScript runs as written, with no compile step: a migration and a collection definition that import a .ts helper
    /// by its extension and use type-only syntax (an interface, annotations, <c>as</c>, <c>satisfies</c>, <c>import type</c>).
    /// </summary>
    private async Task RunsTypeScriptMigrationsAsync(string image, RunAs runAs)
    {
        await using var workspace = CreateScriptsWorkspace("TypeScriptMigrations");

        var up = await DockerRunAsync(image, workspace, [], runAs, "up");

        up.ExitCode.ShouldBe(0, up.ToString());
        up.Output.ShouldContain("✔ 20260401000001 seed-products");
        up.Output.ShouldContain("Applied 1 migration(s) in batch 1 and changed 1 collection(s).");
        workspace.Find("_migrations").Select(s => s["_id"].AsString).ShouldBe(["20260401000001"]);
        workspace.Find("products").Select(p => p["sku"].AsString).ShouldBe(["G-001", "W-001"]);
        var index = workspace.Database.GetCollection<MongoDB.Bson.BsonDocument>("products").Indexes.List(TestContext.Current.CancellationToken)
            .ToList(cancellationToken: TestContext.Current.CancellationToken).Where(i => i["name"].AsString == "sku_unique").ShouldHaveSingleItem();
        index["key"].AsBsonDocument.ShouldBe(new MongoDB.Bson.BsonDocument("sku", 1));
        index["unique"].ToBoolean().ShouldBeTrue();

        var down = await DockerRunAsync(image, workspace, [], runAs, "down", "--batch");

        down.ExitCode.ShouldBe(0, down.ToString());
        workspace.Find("_migrations").ShouldBeEmpty();
        workspace.Find("products").ShouldBeEmpty();
    }

    private Workspace CreateScriptsWorkspace(string fixture)
    {
        var workspace = Workspace.Empty(environment);
        workspace.AddFixture(fixture);
        workspace.WriteConfigFile($$"""
            scripts: {{fixture}}
            mongodb:
              url: ${{{UrlVariable}}}
              databaseName: {{workspace.DatabaseName}}
            lockWaitTimeout: 5
            """);
        return workspace;
    }

    private static string ImageOrSkip(string variable)
    {
        var image = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(image), $"Set {variable} to the image to test.");
        Assert.SkipWhen(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MIGRATE_MONGO_TEST_MONGODB_URL")),
            "Needs the test MongoDB container to be reachable from another container.");
        return image!;
    }

    private Workspace CreateWorkspace(string fixture = "BasicMigrations")
    {
        var workspace = Workspace.FromFixture(environment, fixture);
        workspace.WriteConfigFile($$"""
            project: {{fixture}}
            mongodb:
              url: ${{{UrlVariable}}}
              databaseName: {{workspace.DatabaseName}}
            lockWaitTimeout: 5
            """);
        return workspace;
    }

    private Task<ProcessResult> DockerRunAsync(string image, Workspace workspace, string[] dockerArguments, params string[] arguments) =>
        DockerRunAsync(image, workspace, dockerArguments, RunAs.CurrentUser, arguments);

    private async Task<ProcessResult> DockerRunAsync(string image, Workspace workspace, string[] dockerArguments, RunAs runAs, params string[] arguments)
    {
        var url = new MongoUrlBuilder(environment.MongoUrl) { Server = new MongoServerAddress("host.docker.internal", new MongoUrl(environment.MongoUrl).Server.Port) };
        List<string> run = ["run", "--rm", "--add-host", "host.docker.internal:host-gateway", "-e", $"{UrlVariable}={url}", "-e", "NO_COLOR=1", "-v", $"{workspace.Directory}:/src"];
        if (runAs == RunAs.CurrentUser && OperatingSystem.IsLinux())
        {
            // As the docs say to on Linux: the build output in the mount is then the current user's, so it can be cleaned
            // up. The image doesn't know the UID, so this also checks it works for any user (HOME comes from the image).
            run.AddRange(["--user", $"{await IdAsync(workspace, "-u")}:{await IdAsync(workspace, "-g")}"]);
        }

        return await ProcessHelper.RunAsync("docker", [.. run, .. dockerArguments, image, .. arguments], workspace.Directory, null, TimeSpan.FromMinutes(10));
    }

    private static async Task<string> IdAsync(Workspace workspace, string option) =>
        (await ProcessHelper.RunAsync("id", [option], workspace.Directory, null, TimeSpan.FromSeconds(10))).Output.Trim();

    private static async Task<string> OwnerAsync(Workspace workspace, string path) =>
        (await ProcessHelper.RunAsync("stat", ["-c", "%u", workspace.PathOf(path)], workspace.Directory, null, TimeSpan.FromSeconds(10))).Output.Trim();

    private enum RunAs
    {
        /// <summary>The user running the tests (on Linux; Docker Desktop's mounts don't care).</summary>
        CurrentUser,

        /// <summary>The image's own user.</summary>
        ImageUser,
    }
}
