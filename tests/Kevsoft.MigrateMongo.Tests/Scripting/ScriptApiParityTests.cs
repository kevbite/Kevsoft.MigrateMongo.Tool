using System.Text.RegularExpressions;
using Jint;
using Kevsoft.MigrateMongo.Scripting;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>
/// The script API is described three times: by the runtime that implements it, by the npm package's typings that editors
/// check scripts against, and by the C# it becomes (<see cref="ScriptApi"/>). These tests fail when they drift apart.
/// </summary>
public sealed partial class ScriptApiParityTests : IDisposable
{
    private static readonly string Typings = File.ReadAllText(Path.Combine(RepositoryRoot.Path, "npm", "migrate-mongo", "index.d.ts"));

    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void The_runtime_exports_what_the_typings_declare()
    {
        using var host = new ScriptHost(_folder.Root, null, TestContext.Current.CancellationToken);

        var exports = host.Runtime.GetOwnPropertyKeys().Where(k => k.IsString()).Select(k => k.AsString());

        exports.Order(StringComparer.Ordinal).ShouldBe(TypedExports().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_javascript_api_page_imports_everything_the_module_exports()
    {
        var page = File.ReadAllText(Path.Combine(RepositoryRoot.Path, "wiki", "reference", "JavaScript-API.md"));
        var imports = DocumentedImports().Match(page).Groups["names"].Value;

        var names = LineComment().Replace(imports, "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        names.Order(StringComparer.Ordinal).ShouldBe(TypedExports().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_runtimes_objects_have_the_members_the_typings_declare()
    {
        // Members are a plain object's own properties, or a class instance's prototype's (less the constructor and
        // the runtime's own _helpers), so each level of the cursor classes is compared with its own interface.
        _folder.Write("probe.js", """
            import { collection, view } from '@kevsoft/migrate-mongo';

            const members = o => {
              const source = Object.getPrototypeOf(o) === Object.prototype ? o : Object.getPrototypeOf(o);
              return Object.getOwnPropertyNames(source).filter(k => k !== 'constructor' && !k.startsWith('_'));
            };

            export function probe(db) {
              let builder;
              let viewBuilder;
              collection('orders', c => { builder = c; });
              view('totals', { on: 'orders' }, v => { viewBuilder = v; });
              const orders = db.collection('orders');
              const find = orders.find();
              return {
                Db: members(db),
                Collection: members(orders),
                Cursor: members(Object.getPrototypeOf(find)),
                FindCursor: members(find),
                AggregationCursor: members(orders.aggregate()),
                CollectionBuilder: members(builder),
                IndexesBuilder: members(builder.indexes),
                SearchIndexesBuilder: members(builder.searchIndexes),
                CollectionOptionsBuilder: members(builder.options),
                ValidatorBuilder: members(builder.validator),
                ViewBuilder: members(viewBuilder),
              };
            }
            """);
        using var host = new ScriptHost(_folder.Root, null, TestContext.Current.CancellationToken);

        var probed = host.ToBson(host.Call(host.Import("probe.js").Get("probe"), host.CreateDb())).AsBsonDocument;

        var drift = probed
            .Select(e => (Interface: e.Name, Runtime: e.Value.AsBsonArray.Select(v => v.AsString).Order(StringComparer.Ordinal).ToList(),
                Typed: Members(e.Name).Order(StringComparer.Ordinal).ToList()))
            .Where(e => !e.Runtime.SequenceEqual(e.Typed))
            .Select(e => $"{e.Interface}: the runtime has [{string.Join(", ", e.Runtime)}], the typings [{string.Join(", ", e.Typed)}]");
        drift.ShouldBeEmpty();
    }

    [Fact]
    public void Indexes_take_the_options_the_typings_declare()
    {
        ScriptApi.IndexOptions.Order(StringComparer.Ordinal).ShouldBe(Members("IndexOptions").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Each_option_takes_the_values_the_typings_declare()
    {
        var typed = new Dictionary<string, string[]>
        {
            ["indexes.prune"] = Union("IndexesBuilder", "prune:"),
            ["indexes.onRebuild"] = Union("IndexesBuilder", "onRebuild:"),
            ["onRebuild"] = Union("IndexOptions", @"onRebuild\?:"),
            ["searchIndexes.prune"] = Union("SearchIndexesBuilder", "prune:"),
            ["options.onUnchangeable"] = Union("CollectionOptionsBuilder", "onUnchangeable:"),
            ["options.onConvertToCapped"] = Union("CollectionOptionsBuilder", "onConvertToCapped:"),
            ["granularity"] = Union("CollectionOptionsBuilder", @"granularity\?:"),
            ["validator.level"] = Union("ValidatorBuilder", @"level\(level:"),
            ["validator.action"] = Union("ValidatorBuilder", @"action\(action:"),
        };

        ScriptApi.Choices.Keys.Order(StringComparer.Ordinal).ShouldBe(typed.Keys.Order(StringComparer.Ordinal));
        ScriptApi.Choices.ShouldAllBe(choice => choice.Value.SequenceEqual(typed[choice.Key]));
    }

    [Fact]
    public void Migrations_and_notes_take_the_values_the_typings_declare()
    {
        ScriptApi.TransactionModes.ShouldBe(UnionAt(TypedTransactionMode().Match(Typings).Groups["union"].Value));
        ScriptApi.NoteLevels.ShouldBe(Union("MigrationResults", @"level\?:"));
    }

    [Fact]
    public void The_runtime_checks_every_option_against_the_hosts_values()
    {
        var checkedOptions = RuntimeCheck().Matches(ScriptModule.Runtime).Select(m => m.Groups["what"].Value).Distinct();

        checkedOptions.Order(StringComparer.Ordinal).ShouldBe(ScriptApi.Choices.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>The names the typings export as values (functions and constants), not types.</summary>
    private static IEnumerable<string> TypedExports() => TypedExport().Matches(Typings).Select(m => m.Groups["name"].Value).Distinct();

    /// <summary>An interface's members, as declared at its top level.</summary>
    private static IEnumerable<string> Members(string name) => Member().Matches(Body(name)).Select(m => m.Groups["name"].Value);

    /// <summary>The string literals of the union that follows <paramref name="prefix"/> in an interface.</summary>
    private static string[] Union(string name, string prefix) =>
        UnionAt(Regex.Match(Body(name), prefix + @"\s*(?<union>'[^']*'(?:\s*\|\s*'[^']*')*)").Groups["union"].Value);

    private static string[] UnionAt(string union) => [.. Literal().Matches(union).Select(m => m.Groups["value"].Value)];

    private static string Body(string name)
    {
        var match = Regex.Match(Typings, $@"^export interface {name}\b[^{{]*\{{(?<body>.*?)^\}}", RegexOptions.Singleline | RegexOptions.Multiline);
        match.Success.ShouldBeTrue($"index.d.ts has no interface {name}.");
        return match.Groups["body"].Value;
    }

    [GeneratedRegex(@"^export (?:const|function) (?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex TypedExport();

    [GeneratedRegex(@"^  (?:readonly )?'?(?<name>[\w$]+)'?\??[(:]", RegexOptions.Multiline)]
    private static partial Regex Member();

    [GeneratedRegex(@"'(?<value>[^']*)'")]
    private static partial Regex Literal();

    [GeneratedRegex(@"^export type TransactionMode = (?<union>[^;]*);", RegexOptions.Multiline)]
    private static partial Regex TypedTransactionMode();

    [GeneratedRegex(@"import \{(?<names>.*?)\} from '@kevsoft/migrate-mongo'", RegexOptions.Singleline)]
    private static partial Regex DocumentedImports();

    [GeneratedRegex("//.*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\bcheck\(\w+, '(?<what>[\w.]+)'\)")]
    private static partial Regex RuntimeCheck();
}
