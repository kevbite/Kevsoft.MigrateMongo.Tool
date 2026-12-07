using System.Runtime.InteropServices;
using Shouldly;

namespace Kevsoft.MigrateMongo.IntegrationTests;

/// <summary>
/// MONGODB-AWS URLs. The local server doesn't do AWS IAM auth, so these check the wiring: without the
/// Kevsoft.MigrateMongo.Aws package the run fails up front with instructions; with it the driver signs and the server rejects.
/// </summary>
public sealed class AwsAuthenticationTests(IntegrationEnvironment environment)
{
    private static readonly Dictionary<string, string?> FakeCredentials = new()
    {
        ["AWS_ACCESS_KEY_ID"] = "AKIAIOSFODNN7EXAMPLE",
        ["AWS_SECRET_ACCESS_KEY"] = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
        ["AWS_SESSION_TOKEN"] = "fake-session-token",
    };

    private Workspace CreateWorkspace()
    {
        var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        var separator = environment.MongoUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        workspace.WriteConfigFile($"""
            project: BasicMigrations
            mongodb:
              url: {environment.MongoUrl}{separator}authSource=%24external&authMechanism=MONGODB-AWS&serverSelectionTimeoutMS=3000
              databaseName: {workspace.DatabaseName}
            lockWaitTimeout: 5
            """);
        return workspace;
    }

    [Fact]
    public async Task Without_the_aws_package_the_run_says_which_package_to_add()
    {
        await using var workspace = CreateWorkspace();

        var status = await workspace.RunAsync(["status"], FakeCredentials);

        status.ExitCode.ShouldNotBe(0, status.ToString());
        status.ToString().ShouldContain("needs the Kevsoft.MigrateMongo.Aws package");
        status.ToString().ShouldContain("dotnet add package Kevsoft.MigrateMongo.Aws");
    }

    [Fact]
    public async Task With_the_aws_package_the_driver_authenticates_with_aws()
    {
        await using var workspace = CreateWorkspace();
        var project = workspace.PathOf("BasicMigrations", "BasicMigrations.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace(
            """<PackageReference Include="MongoDB.Driver" Version="$(MigrateMongoDriverVersion)" />""",
            """<PackageReference Include="MongoDB.Driver" Version="$(MigrateMongoDriverVersion)" /><PackageReference Include="Kevsoft.MigrateMongo.Aws" Version="$(MigrateMongoVersion)" />"""));

        var status = await workspace.RunAsync(["status"], FakeCredentials);

        status.ExitCode.ShouldNotBe(0, status.ToString());
        status.ToString().ShouldNotContain("needs the Kevsoft.MigrateMongo.Aws package");
        status.ToString().ShouldContain("MONGODB-AWS");
        workspace.CollectionNames().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_trimmed_app_that_references_the_aws_package_registers_it()
    {
        // Nothing in the app's own code refers to the package; the trimmer has to keep its registration anyway.
        await using var workspace = Workspace.Empty(environment);
        var project = workspace.PathOf("TrimmedApp");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "TrimmedApp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <PublishTrimmed>true</PublishTrimmed>
                <SelfContained>true</SelfContained>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="MongoDB.Driver" Version="$(MigrateMongoDriverVersion)" />
                <PackageReference Include="Kevsoft.MigrateMongo.Aws" Version="$(MigrateMongoVersion)" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "Program.cs"), """
            using Kevsoft.MigrateMongo.MongoDriver;
            using MongoDB.Driver;

            MongoAuthentication.EnsureSupported(MongoClientSettings.FromConnectionString("mongodb://localhost/?authSource=%24external&authMechanism=MONGODB-AWS"));
            System.Console.WriteLine($"MONGODB-AWS registered: {MongoAuthentication.IsRegistered("MONGODB-AWS")}");
            """);
        var output = Path.Combine(project, "out");

        await Dotnet.RunAsync(project, environment.ProcessEnvironment,
            "publish", "-c", "Release", "-r", RuntimeInformation.RuntimeIdentifier, "-o", output, "-nologo");
        var run = await ProcessHelper.RunAsync(
            Path.Combine(output, OperatingSystem.IsWindows() ? "TrimmedApp.exe" : "TrimmedApp"), [], project, environment.ProcessEnvironment, TimeSpan.FromMinutes(1));

        run.ExitCode.ShouldBe(0, run.ToString());
        run.Output.ShouldContain("MONGODB-AWS registered: True");
    }
}
