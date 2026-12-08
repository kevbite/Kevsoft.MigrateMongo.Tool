using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Architecture;

/// <summary>
/// The boundaries between the projects in src. Project references and package references come from the project files,
/// as they become the NuGet dependencies users get; what an assembly calls comes from the compiled assembly.
/// </summary>
public sealed class ArchitectureTests
{
    private const string Engine = "Kevsoft.MigrateMongo";
    private const string Abstractions = "Kevsoft.MigrateMongo.Abstractions";
    private const string Aws = "Kevsoft.MigrateMongo.Aws";
    private const string Cli = "Kevsoft.MigrateMongo.Cli";
    private const string Contracts = "Kevsoft.MigrateMongo.Contracts";
    private const string Hosting = "Kevsoft.MigrateMongo.Hosting";
    private const string MongoDriver = "Kevsoft.MigrateMongo.MongoDriver";
    private const string Runner = "Kevsoft.MigrateMongo.Runner";
    private const string Scripting = "Kevsoft.MigrateMongo.Scripting";
    private const string Tool = "Kevsoft.MigrateMongo.Tool";
    private const string Tunnel = "Kevsoft.MigrateMongo.Tunnel";
    private const string Templates = "Kevsoft.MigrateMongo.Templates";
    private const string Tests = "Kevsoft.MigrateMongo.Tests";

    private static readonly Dictionary<string, Project> Projects = LoadProjects("src");

    private static readonly Dictionary<string, Project> TestProjects = LoadProjects("tests");

    [Fact]
    public void The_projects_are_found() =>
        Projects.Keys.ShouldBe(
            [Engine, Abstractions, Aws, Cli, Contracts, Hosting, MongoDriver, Runner, Scripting, Tool, Tunnel,
             "Kevsoft.MigrateMongo.SourceGenerator", Templates],
            ignoreOrder: true);

    /// <summary>
    /// The packages a release publishes (it pushes whatever <c>dotnet pack</c> makes). Adding one is a decision: list
    /// it in wiki/reference/Packages.md and in the integration tests' local feed too.
    /// </summary>
    [Fact]
    public void Only_these_projects_are_packages() =>
        Projects.Values.Where(p => p.IsPackable).Select(p => p.Name).ShouldBe(
            [Engine, Abstractions, Aws, Cli, Contracts, Hosting, MongoDriver, Runner, Tool, Tunnel, Templates],
            ignoreOrder: true);

    /// <summary>
    /// Scripting is internal to the tool: it ships inside the tool's packages, Native AOT binaries and Docker images and
    /// is never published on its own, so nothing but the tool (and its tests) can reference it.
    /// </summary>
    [Fact]
    public void Scripting_is_internal_to_the_tool()
    {
        Projects[Scripting].IsPackable.ShouldBeFalse();
        Projects.Values.Concat(TestProjects.Values)
            .Where(p => p.ProjectReferences.Contains(Scripting))
            .Select(p => p.Name)
            .ShouldBe([Tool, Tests], ignoreOrder: true);
    }

    [Fact]
    public void Contracts_has_no_dependencies()
    {
        Projects[Contracts].ProjectReferences.ShouldBeEmpty();
        Projects[Contracts].PackageReferences.ShouldBeEmpty();
    }

    [Fact]
    public void The_engine_depends_only_on_Abstractions_and_Contracts()
    {
        Projects[Engine].ProjectReferences.ShouldBe([Abstractions, Contracts], ignoreOrder: true);
        Projects[Engine].PackageReferences.ShouldBeEmpty();
    }

    /// <summary>
    /// JavaScript/TypeScript migrations and SSH tunnels run in the tool, so C# runners and Hosting don't carry Jint or
    /// SSH.NET (users reference Tunnel themselves to tunnel without the tool). Only the runner and the tool parse the
    /// command line and migrate-mongo.yaml.
    /// </summary>
    [Theory]
    [InlineData(Scripting, new[] { Tool })]
    [InlineData(Tunnel, new[] { Tool })]
    [InlineData(Cli, new[] { Runner, Tool })]
    [InlineData(Tool, new string[0])]
    public void Only_these_projects_depend_on(string project, string[] dependents) =>
        Projects.Keys.Where(p => p != project && Closure(p).Contains(project)).ShouldBe(dependents, ignoreOrder: true);

    /// <summary>Each third-party package is referenced by the project that wraps it, and nothing else.</summary>
    [Theory]
    // The tool references the driver only to pin the newer version it ships with (ToolMongoDriverVersion).
    [InlineData("MongoDB.Driver", new[] { Abstractions, MongoDriver, Tool })]
    [InlineData("MongoDB.Driver.Authentication.AWS", new[] { Aws })]
    [InlineData("Jint", new[] { Scripting })]
    [InlineData("SSH.NET", new[] { Tunnel })]
    [InlineData("YamlDotNet", new[] { Cli })]
    [InlineData("System.CommandLine", new[] { Cli })]
    [InlineData("Microsoft.Extensions.Hosting.Abstractions", new[] { Hosting })]
    [InlineData("Microsoft.Extensions.Options.ConfigurationExtensions", new[] { Hosting })]
    [InlineData("Microsoft.Extensions.DependencyInjection", new[] { Runner })]
    public void Package_is_referenced_only_by(string package, string[] projects) =>
        Projects.Values.Where(p => p.PackageReferences.Contains(package)).Select(p => p.Name).ShouldBe(projects, ignoreOrder: true);

    /// <summary>An app that runs migrations itself gets the engine and the driver adapter, not the tool's dependencies.</summary>
    [Fact]
    public void Hosting_does_not_pull_in_the_command_line_scripting_or_tunnels() =>
        Closure(Hosting).Intersect([Cli, Runner, Scripting, Tunnel, Tool, "YamlDotNet", "System.CommandLine", "Jint", "SSH.NET"]).ShouldBeEmpty();

    [Fact]
    public void The_runner_does_not_pull_in_scripting_or_tunnels() =>
        Closure(Runner).Intersect([Scripting, Tunnel, "Jint", "SSH.NET"]).ShouldBeEmpty();

    /// <summary>
    /// The engine reaches MongoDB only through <c>IMigrationStore</c> and <c>IMigrationExecutor</c>, which MongoDriver
    /// implements. It sees driver types only in Abstractions' signatures (a collection definition's <c>Declare</c>
    /// takes an <c>IMongoDatabase</c>), and never calls them.
    /// </summary>
    [Fact]
    public void The_engine_calls_no_MongoDB_driver_members() =>
        MembersCalled(Engine).Where(m => m.StartsWith("MongoDB.", StringComparison.Ordinal)).ShouldBeEmpty();

    /// <summary>The protocol, command line and tunnel code don't reference the driver at all.</summary>
    [Theory]
    [InlineData(Contracts)]
    [InlineData(Cli)]
    [InlineData(Tunnel)]
    public void Does_not_reference_the_MongoDB_driver(string assembly) =>
        Assembly.Load(assembly).GetReferencedAssemblies().Select(a => a.Name).ShouldNotContain(
            name => name != null && name.StartsWith("MongoDB.", StringComparison.Ordinal));

    /// <summary>Every method, constructor and field an assembly uses from other assemblies, as <c>Namespace.Type.Member</c>.</summary>
    private static List<string> MembersCalled(string assembly)
    {
        using var stream = File.OpenRead(Assembly.Load(assembly).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.MemberReferences
            .Select(metadata.GetMemberReference)
            .Select(m => $"{TypeName(metadata, m.Parent)}.{metadata.GetString(m.Name)}")
            .ToList();
    }

    private static string? TypeName(MetadataReader metadata, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
                var type = metadata.GetTypeReference((TypeReferenceHandle)handle);
                return type.ResolutionScope.Kind == HandleKind.TypeReference
                    ? $"{TypeName(metadata, (TypeReferenceHandle)type.ResolutionScope)}+{metadata.GetString(type.Name)}"
                    : $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}";
            case HandleKind.TypeSpecification:
                // A generic instantiation, e.g. IMongoCollection<BsonDocument>: the generic type is what's called.
                var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                {
                    return null;
                }

                signature.ReadSignatureTypeCode();
                return TypeName(metadata, signature.ReadTypeHandle());
            default:
                return null;
        }
    }

    /// <summary>The project and package names a project depends on, directly or through its project references.</summary>
    private static HashSet<string> Closure(string project)
    {
        var closure = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([project]);
        while (pending.TryPop(out var name))
        {
            foreach (var reference in Projects[name].ProjectReferences.Where(closure.Add))
            {
                pending.Push(reference);
            }

            closure.UnionWith(Projects[name].PackageReferences);
        }

        return closure;
    }

    private static Dictionary<string, Project> LoadProjects(string folder) =>
        Directory.GetDirectories(Path.Combine(RepositoryRoot.Path, folder))
            .Select(directory => Path.Combine(directory, Path.GetFileName(directory) + ".csproj"))
            .Where(File.Exists)
            .Select(Project.Load)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);

    private sealed record Project(string Name, bool IsPackable, IReadOnlyList<string> ProjectReferences, IReadOnlyList<string> PackageReferences)
    {
        public static Project Load(string path)
        {
            var project = XDocument.Load(path);
            return new Project(
                Path.GetFileNameWithoutExtension(path),
                // Directory.Build.props makes every project unpackable unless its project file says otherwise.
                project.Descendants("IsPackable").LastOrDefault()?.Value == "true",
                // The source generator is referenced as an analyzer, not as an assembly or a package dependency.
                project.Descendants("ProjectReference")
                    .Where(r => (string?)r.Attribute("ReferenceOutputAssembly") != "false")
                    .Select(r => Path.GetFileNameWithoutExtension(((string)r.Attribute("Include")!).Replace('\\', '/')))
                    .ToList(),
                project.Descendants("PackageReference").Select(r => (string)r.Attribute("Include")!).ToList());
        }
    }
}
