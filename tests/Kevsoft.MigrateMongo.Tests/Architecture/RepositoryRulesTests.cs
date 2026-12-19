using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Architecture;

/// <summary>
/// Rules in AGENTS.md that a build or another test wouldn't catch. Each failure message says what the rule is, so a test
/// that fails here is a decision to make, not a list to update.
/// </summary>
public sealed partial class RepositoryRulesTests
{
    private const string Scripting = "Kevsoft.MigrateMongo.Scripting";

    /// <summary>
    /// The owner's decision: Kevsoft.MigrateMongo.Scripting ships only inside the tool and is never published to NuGet
    /// on its own. CI's check-packages.sh compares what's packed with .github/nuget-packages.txt; this keeps that list
    /// and the projects in step without packing anything.
    /// </summary>
    [Fact]
    public void The_release_package_list_is_the_packable_projects_and_the_tool_packages()
    {
        var listed = File.ReadLines(Path.Combine(RepositoryRoot.Path, ".github", "nuget-packages.txt"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();

        var tool = XDocument.Load(ProjectFile("Kevsoft.MigrateMongo.Tool"));
        var toolPackages = tool.Descendants("ToolPackageRuntimeIdentifiers").Single().Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(rid => "Kevsoft.MigrateMongo.Tool." + rid);
        var packable = Directory.GetDirectories(Path.Combine(RepositoryRoot.Path, "src"))
            .Select(Path.GetFileName)
            .Where(name => File.Exists(ProjectFile(name!)) && IsPackable(ProjectFile(name!)))
            .Select(name => name!);

        listed.ShouldNotContain(Scripting, "Kevsoft.MigrateMongo.Scripting ships inside the tool and is never published on its own.");
        listed.ShouldBe(packable.Concat(toolPackages), ignoreOrder: true);
    }

    /// <summary>
    /// Decided against in section 1 of the December 2026 review: lock files fail restore under the driver-version override
    /// CI uses (-p:MongoDriverVersion) and under RID-specific restores, and they pin SDK-implicit packages that change with
    /// every SDK patch. nuget.config's source mapping and minimum package age cover what they'd protect against.
    /// </summary>
    [Fact]
    public void No_project_restores_with_a_lock_file()
    {
        BuildFiles().Where(file => XDocument.Load(file).Descendants("RestorePackagesWithLockFile").Any())
            .ShouldBeEmpty("NuGet lock files were decided against (see ARCHITECTURE.md, Decisions).");
        SourceFolders().SelectMany(folder => Directory.EnumerateFiles(folder, "packages.lock.json", SearchOption.AllDirectories))
            .Where(file => !IsBuildOutput(file))
            .ShouldBeEmpty("NuGet lock files were decided against (see ARCHITECTURE.md, Decisions).");
    }

    /// <summary>
    /// Warnings are errors, and project files don't switch them off. Each <c>NoWarn</c> here has its reason next to it in
    /// the project file; a new one is a decision for review, not a way to get a build green. Rules switched off for code
    /// go in .editorconfig with a reason.
    /// </summary>
    [Fact]
    public void Project_files_suppress_only_these_warnings()
    {
        var suppressed = BuildFiles()
            .SelectMany(file => XDocument.Load(file).Descendants("NoWarn")
                .SelectMany(noWarn => noWarn.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(code => code != "$(NoWarn)")
                .Select(code => $"{Path.GetFileName(file)}: {code}"))
            .ToList();

        suppressed.ShouldBe(
            [
                // The libraries' public API is documented; tests, the generator, templates and the tool have none.
                "Directory.Build.targets: CS1591",
                // Analyzer release tracking isn't used: the generator's diagnostics are listed on the wiki's Build Errors page.
                "Kevsoft.MigrateMongo.SourceGenerator.csproj: RS2008",
                // A template package has no lib/ folder to match its target framework.
                "Kevsoft.MigrateMongo.Templates.csproj: NU5128",
                // The driver's and Jint's trim warnings for code scripts never reach, accepted for the tool's Native AOT
                // build only (the project file says why).
                "Kevsoft.MigrateMongo.Tool.csproj: IL2104",
                "Kevsoft.MigrateMongo.Tool.csproj: IL3053",
                "Kevsoft.MigrateMongo.Tool.csproj: IL2026",
            ],
            ignoreOrder: true);
    }

    /// <summary>
    /// The same in the libraries' code: each <c>#pragma warning disable</c> and <c>[SuppressMessage]</c> in src has its
    /// reason beside it. Rules switched off for whole folders are in .editorconfig, each with its reason.
    /// </summary>
    [Fact]
    public void Code_suppresses_only_these_warnings()
    {
        var suppressed = Directory.EnumerateFiles(Path.Combine(RepositoryRoot.Path, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file))
            .SelectMany(file => CodeSuppression().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetFileName(file)}: {m.Groups["code"].Value}"))
            .ToList();

        suppressed.ShouldBe(
            [
                // The stdin reader stays open: a background task may still be reading it for "cancel" when RunAsync returns.
                "MigrateMongoRunner.cs: CA2000",
                // A trimmed reference can't hold migrations; the trimmed tool runs only scripts, so it never scans.
                "CompiledMigrationSource.cs: IL2026",
                // TrackedCollection<T> wraps an IMongoCollection<T>, and is named after it.
                "TrackedCollection.cs: CA1711",
                // OpenSSH's hashed known_hosts entries are HMAC-SHA1 by definition; this only reads them.
                "HostKeyVerifier.cs: CA5350",
            ],
            ignoreOrder: true);
    }

    /// <summary>
    /// <c>ScriptEngine</c> is the only place a Jint engine is created, so the sandbox's options (no .NET interop, no
    /// <c>require</c>, cancellation, the stack guard and the regular expression timeout) apply to every script. Read from
    /// the compiled code, so <c>new(...)</c>, lambdas and helper methods can't hide one.
    /// </summary>
    [Fact]
    public void Only_ScriptEngine_creates_a_Jint_engine() =>
        new[] { Scripting, "migrate-mongo" }
            .SelectMany(assembly => TypesThatCreate(assembly, "Jint.Engine"))
            .Distinct()
            .ShouldBe(["Kevsoft.MigrateMongo.Scripting.ScriptEngine"], "Create Jint engines through ScriptEngine, which sets the sandbox's options.");

    private static string ProjectFile(string name) => Path.Combine(RepositoryRoot.Path, "src", name, name + ".csproj");

    // Directory.Build.props makes every project unpackable unless its project file says otherwise.
    private static bool IsPackable(string projectFile) =>
        XDocument.Load(projectFile).Descendants("IsPackable").LastOrDefault()?.Value == "true";

    private static IEnumerable<string> SourceFolders() =>
        [Path.Combine(RepositoryRoot.Path, "src"), Path.Combine(RepositoryRoot.Path, "tests")];

    /// <summary>Every project, props and targets file in the repository (not in build output).</summary>
    private static IEnumerable<string> BuildFiles() =>
        Directory.EnumerateFiles(RepositoryRoot.Path, "Directory.*.*", SearchOption.TopDirectoryOnly)
            .Where(file => file.EndsWith(".props", StringComparison.Ordinal) || file.EndsWith(".targets", StringComparison.Ordinal))
            .Concat(SourceFolders().SelectMany(folder => Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                .Where(file => file.EndsWith(".csproj", StringComparison.Ordinal) || file.EndsWith(".props", StringComparison.Ordinal) ||
                               file.EndsWith(".targets", StringComparison.Ordinal))))
            .Where(file => !IsBuildOutput(file));

    private static bool IsBuildOutput(string file) =>
        Path.GetRelativePath(RepositoryRoot.Path, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part is "bin" or "obj" or "node_modules");

    /// <summary>The outermost types (so a lambda's closure counts as the type that wrote it) whose code calls <c>new</c> on <paramref name="type"/>.</summary>
    private static List<string> TypesThatCreate(string assembly, string type)
    {
        using var stream = File.OpenRead(Assembly.Load(assembly).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var constructors = metadata.MemberReferences
            .Where(h => metadata.GetString(metadata.GetMemberReference(h).Name) == ".ctor" && TypeName(metadata, metadata.GetMemberReference(h).Parent) == type)
            .Select(h => MetadataTokens.GetToken(h))
            .ToHashSet();

        var creators = new List<string>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var definition = metadata.GetTypeDefinition(handle);
            var creates = definition.GetMethods()
                .Select(metadata.GetMethodDefinition)
                .Where(m => m.RelativeVirtualAddress != 0)
                .Any(m => CallsNew(pe.GetMethodBody(m.RelativeVirtualAddress).GetILReader(), constructors));
            if (creates)
            {
                var outermost = definition;
                while (outermost.GetDeclaringType() is { IsNil: false } declaring)
                {
                    outermost = metadata.GetTypeDefinition(declaring);
                }

                creators.Add($"{metadata.GetString(outermost.Namespace)}.{metadata.GetString(outermost.Name)}");
            }
        }

        return creators;
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    /// <summary>Walks a method's IL, instruction by instruction, for a <c>newobj</c> of one of <paramref name="constructors"/>.</summary>
    private static bool CallsNew(BlobReader il, HashSet<int> constructors)
    {
        while (il.RemainingBytes > 0)
        {
            var first = il.ReadByte();
            var opCode = OpCodesByValue[first == 0xFE ? unchecked((short)(0xFE00 | il.ReadByte())) : first];
            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    il.Offset += 1;
                    break;
                case OperandType.InlineVar:
                    il.Offset += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    il.Offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    // The number of targets, then a 4-byte offset for each. (Read first: `Offset +=` reads Offset before
                    // the right-hand side runs.)
                    var targets = il.ReadInt32();
                    il.Offset += 4 * targets;
                    break;
                case OperandType.InlineMethod:
                    if (il.ReadInt32() is var token && opCode == OpCodes.Newobj && constructors.Contains(token))
                    {
                        return true;
                    }

                    break;
                default:
                    // InlineBrTarget, InlineField, InlineI, InlineSig, InlineString, InlineTok, InlineType, ShortInlineR.
                    il.Offset += 4;
                    break;
            }
        }

        return false;
    }

    // #pragma warning disable CA2000, and [SuppressMessage("Category", "CA1711", ...)] or [UnconditionalSuppressMessage(...)].
    [GeneratedRegex("""^\s*#pragma warning disable (?<code>\w+)|SuppressMessage\(\s*"[^"]*",\s*"(?<code>\w+)""", RegexOptions.Multiline)]
    private static partial Regex CodeSuppression();

    private static string? TypeName(MetadataReader metadata, EntityHandle handle) =>
        handle.Kind == HandleKind.TypeReference && metadata.GetTypeReference((TypeReferenceHandle)handle) is var type
            ? $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}"
            : null;
}
