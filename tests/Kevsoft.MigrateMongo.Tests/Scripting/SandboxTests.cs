using Jint;
using Jint.Native.Object;
using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tests.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>
/// Pins the script sandbox that "Trust model" in wiki/concepts/JavaScript-Runtime.md describes: everything a JavaScript or
/// TypeScript script could use to reach the host rather than the database. Each test is one way out that must stay shut,
/// so a change to the engine's options (<see cref="ScriptEngine"/>), a Jint upgrade or a new native that opens one fails
/// here. A failure here is a security question, not a test to update: read the trust model first.
/// </summary>
public sealed class SandboxTests : IDisposable
{
    private const string Secret = "TOP-SECRET";

    private readonly ScriptFolder _folder = new();
    private readonly ScriptFolder _outside = new();

    public SandboxTests() =>
        _outside.Write("secret.js", $"export const secret = '{Secret}';").Write("secret.json", $$"""{ "secret": "{{Secret}}" }""");

    public void Dispose()
    {
        _folder.Dispose();
        _outside.Dispose();
    }

    private string OutsideFile(string name) => Path.Combine(_outside.Root, name);

    /// <summary>
    /// Runs a file's top-level code the way discovery does (on a script thread, with no database) and returns what it
    /// exports as <c>r</c> (a CommonJS file's <c>module.exports.r</c>), as a string.
    /// </summary>
    private async Task<string> Evaluate(string code, string file = "migrations/1-probe.js", ScriptFolder? folder = null)
    {
        folder ??= _folder;
        folder.Write(file, code);
        var root = folder.Root;
        return await ScriptThread.Run(() =>
        {
            using var host = new ScriptHost(root, null, TestContext.Current.CancellationToken);
            var module = host.Import(file);
            var r = module.Get("r");
            if (r.IsUndefined() && module.Get("default") is ObjectInstance commonJs)
            {
                r = commonJs.Get("r");
            }

            return r.ToString();
        }, TestContext.Current.CancellationToken);
    }

    /// <summary>Makes a symbolic link, or skips the test where the user isn't allowed to (Windows without the privilege).</summary>
    private static void Link(string path, string target, bool directory = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(path, target);
            }
            else
            {
                File.CreateSymbolicLink(path, target);
            }
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException)
        {
            Assert.Skip($"Can't create symbolic links here: {e.Message}");
        }
    }

    [Fact]
    public async Task The_global_object_holds_only_ECMAScript_and_the_tools_own_globals()
    {
        var globals = await Evaluate("export const r = Object.getOwnPropertyNames(globalThis).sort().join(' ');");

        // ECMAScript's built-ins as Jint provides them, then the tool's own two: __mm (the natives the runtime module
        // calls) and console. A name that appears here after a Jint upgrade or a change to the engine's options is
        // something scripts can now reach: check what it can do before adding it.
        globals.Split(' ').ShouldBe(
            [
                "AggregateError", "Array", "ArrayBuffer", "AsyncDisposableStack", "AsyncIterator", "Atomics", "BigInt",
                "BigInt64Array", "BigUint64Array", "Boolean", "DataView", "Date", "DisposableStack", "Error", "EvalError",
                "FinalizationRegistry", "Float16Array", "Float32Array", "Float64Array", "Function", "Generator", "Infinity",
                "Int16Array", "Int32Array", "Int8Array", "Intl", "Iterator", "JSON", "Map", "Math", "NaN", "Number", "Object",
                "Promise", "Proxy", "RangeError", "ReferenceError", "Reflect", "RegExp", "Set", "ShadowRealm",
                "SharedArrayBuffer", "String", "SuppressedError", "Symbol", "SyntaxError", "Temporal", "TypeError",
                "TypedArray", "URIError", "Uint16Array", "Uint32Array", "Uint8Array", "Uint8ClampedArray", "WeakMap",
                "WeakRef", "WeakSet", "__mm", "console", "decodeURI", "decodeURIComponent", "encodeURI",
                "encodeURIComponent", "escape", "eval", "globalThis", "isFinite", "isNaN", "parseFloat", "parseInt",
                "toString", "undefined", "unescape",
            ],
            ignoreOrder: true);
    }

    [Fact]
    public async Task Discovery_can_reach_no_database_and_up_reaches_it_only_through_the_tools_natives()
    {
        const string code = """
            import '@kevsoft/migrate-mongo';
            export const r = Object.getOwnPropertyNames(__mm).sort().join(' ');
            """;

        // Discovery (status, plan, validate, ...) runs top-level code with no connection: the natives only make values.
        var discovery = await Evaluate(code);
        discovery.Split(' ').ShouldBe(["api", "decimal128", "host", "long", "objectId", "objectIdFromTime", "timestamp", "uuid"], ignoreOrder: true);

        // Running a migration adds the database natives, and nothing else. A new native here is a new way for scripts to
        // reach the host: it must only act on the migration's database, through its context.
        var database = DriverFake.Of<IMongoDatabase>(m => m.Name == "get_DatabaseNamespace" ? new DatabaseNamespace("shop") : throw new NotSupportedException(m.Name));
        var context = new MigrationContext(database, null, NullLogger.Instance, null!,
            new MigrationRunInfo("run-1", 1, MigrationDirection.Up, false, null), new MigrationResults());
        _folder.Write("migrations/2-up.js", code);
        var running = await ScriptThread.Run(() =>
        {
            using var host = new ScriptHost(_folder.Root, context, TestContext.Current.CancellationToken);
            return host.Import("migrations/2-up.js").Get("r").ToString();
        }, TestContext.Current.CancellationToken);
        running.Split(' ').Except(discovery.Split(' ')).ShouldBe(["closeCursor", "databaseName", "nextBatch", "run"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("typeof importNamespace")]
    [InlineData("typeof System")]
    [InlineData("typeof clrHelper")]
    [InlineData("typeof console.log.GetType")]
    [InlineData("typeof __mm.objectId(null).GetType")]
    [InlineData("eval('typeof importNamespace')")]
    [InlineData("new Function('return typeof importNamespace')()")]
    [InlineData("console.log.constructor('return typeof System')()")]
    [InlineData("new ShadowRealm().evaluate('typeof importNamespace')")]
    public async Task No_dotnet_types_or_objects_are_reachable(string expression)
    {
        (await Evaluate($"export const r = {expression};")).ShouldBe("undefined");
    }

    [Theory]
    [InlineData("require")]
    [InlineData("process")]
    [InlineData("Buffer")]
    [InlineData("global")]
    [InlineData("fetch")]
    [InlineData("XMLHttpRequest")]
    [InlineData("WebSocket")]
    [InlineData("WebAssembly")]
    [InlineData("setTimeout")]
    [InlineData("setInterval")]
    [InlineData("setImmediate")]
    [InlineData("importScripts")]
    [InlineData("Deno")]
    [InlineData("Bun")]
    public async Task Node_and_browser_platform_apis_are_absent(string name)
    {
        (await Evaluate($"export const r = typeof {name};")).ShouldBe("undefined");
    }

    [Theory]
    [InlineData("fs")]
    [InlineData("../lib/helper.js")]
    [InlineData("@kevsoft/migrate-mongo/package.json")]
    public async Task CommonJS_require_loads_only_the_tools_module(string specifier)
    {
        _folder.Write("lib/helper.js", $"export const secret = '{Secret}';");

        var outcome = await Evaluate($"let r; try {{ r = require('{specifier}').secret; }} catch (e) {{ r = String(e); }} module.exports.r = r;");

        outcome.ShouldContain($"require('{specifier}') isn't supported");
    }

    public static TheoryData<string> OutsidePaths() =>
    [
        "../../{outside}/secret.js",
        "{absolute}",
        "{fileUrl}",
        "http://localhost:1/secret.js",
        "https://localhost:1/secret.js",
        "data:text/javascript,export const secret = 1",
        "node:fs",
        "../../{root}-sibling/secret.js",
    ];

    private string Specifier(string template) => template
        .Replace("{outside}", Path.GetFileName(_outside.Root), StringComparison.Ordinal)
        .Replace("{root}", Path.GetFileName(_folder.Root), StringComparison.Ordinal)
        .Replace("{absolute}", OutsideFile("secret.js").Replace('\\', '/'), StringComparison.Ordinal)
        .Replace("{fileUrl}", new Uri(OutsideFile("secret.js")).AbsoluteUri, StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(OutsidePaths))]
    public async Task Imports_outside_the_scripts_folder_are_refused(string specifier)
    {
        // The sibling's name starts with the root's, so a check that only compares prefixes would let it through.
        using var sibling = new SiblingFolder(_folder.Root + "-sibling");
        var code = $"import {{ secret }} from '{Specifier(specifier)}'; export const r = secret;";

        var error = await Should.ThrowAsync<ScriptException>(() => Evaluate(code));

        error.Message.ShouldContain("Unauthorized Module Path");
    }

    [Theory]
    [InlineData("fs")]
    [InlineData("lodash")]
    [InlineData("node_modules/lodash/index.js")]
    public async Task Imports_by_name_load_only_the_tools_module(string specifier)
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Evaluate($"import x from '{specifier}'; export const r = x;"));

        error.Message.ShouldBe($"migrations/1-probe.js: Only '@kevsoft/migrate-mongo' and files in the scripts folder (paths starting ./ or ../) can be imported in module 'migrations/1-probe.js': '{specifier}'");
    }

    [Theory]
    [MemberData(nameof(OutsidePaths))]
    public async Task Dynamic_imports_outside_the_scripts_folder_are_refused(string specifier)
    {
        using var sibling = new SiblingFolder(_folder.Root + "-sibling");
        var load = $"import('{Specifier(specifier)}').then(m => m.secret, e => 'refused: ' + e)";

        // From an ES module, where Jint throws, and from CommonJS, where the import is relative to another location.
        var fromModule = await Outcome(() => Evaluate($"export const r = await {load};"));
        var fromCommonJs = await Outcome(() => Evaluate($"module.exports.r = 'pending'; {load}.then(v => {{ module.exports.r = v; }});", "migrations/2-probe.js"));

        fromModule.ShouldNotContain(Secret);
        fromModule.ShouldContain("Unauthorized Module Path");
        fromCommonJs.ShouldNotContain(Secret);
        (fromCommonJs.Contains("Unauthorized Module Path", StringComparison.Ordinal) || fromCommonJs.StartsWith("refused", StringComparison.Ordinal))
            .ShouldBeTrue(fromCommonJs);
    }

    private static async Task<string> Outcome(Func<Task<string>> evaluate)
    {
        try
        {
            return await evaluate();
        }
        catch (ScriptException e)
        {
            return e.Message;
        }
    }

    [Theory]
    [InlineData("import { secret } from '../lib/secret.js'; export const r = secret;")]
    [InlineData("import data from '../lib/secret.json' with { type: 'json' }; export const r = data.secret;")]
    [InlineData("import { secret } from '../linked/secret.js'; export const r = secret;")]
    [InlineData("export const r = await import('../lib/secret.js').then(m => m.secret, e => 'refused: ' + e);")]
    public async Task Links_in_the_scripts_folder_that_lead_outside_it_are_refused(string code)
    {
        Link(Path.Combine(_folder.Root, "lib", "secret.js"), OutsideFile("secret.js"));
        Link(Path.Combine(_folder.Root, "lib", "secret.json"), OutsideFile("secret.json"));
        Link(Path.Combine(_folder.Root, "linked"), _outside.Root, directory: true);

        var outcome = await Outcome(() => Evaluate(code));

        outcome.ShouldNotContain(Secret);
        outcome.ShouldContain("Can't import a link to a file outside the scripts folder");
    }

    [Fact]
    public async Task Links_that_stay_in_the_scripts_folder_still_work()
    {
        _folder.Write("lib/real/helper.js", "export const value = 'inside';");
        Link(Path.Combine(_folder.Root, "lib", "helper.js"), Path.Combine("real", "helper.js"));
        Link(Path.Combine(_folder.Root, "shared"), Path.Combine(_folder.Root, "lib", "real"), directory: true);

        (await Evaluate("import { value } from '../lib/helper.js'; import { value as other } from '../shared/helper.js'; export const r = value + ' ' + other;"))
            .ShouldBe("inside inside");
    }

    [Fact]
    public async Task A_scripts_folder_reached_through_a_link_still_imports_its_own_files()
    {
        _folder.Write("lib/helper.js", "export const value = 'inside';");
        using var links = new ScriptFolder();
        var linkedRoot = Path.Combine(links.Root, "scripts");
        Link(linkedRoot, _folder.Root, directory: true);

        var loaded = await new ScriptMigrationSource(linkedRoot).LoadAsync(TestContext.Current.CancellationToken);
        loaded.Migrations.ShouldBeEmpty();
        _folder.Write("migrations/1-probe.js", "import { value } from '../lib/helper.js'; export async function up() {} export const r = value;");
        (await new ScriptMigrationSource(linkedRoot).LoadAsync(TestContext.Current.CancellationToken)).Migrations.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_migration_that_is_a_link_to_a_file_outside_the_scripts_folder_is_refused()
    {
        _outside.Write("1-elsewhere.js", "export async function up() {}");
        Link(Path.Combine(_folder.Root, "migrations", "1-elsewhere.js"), OutsideFile("1-elsewhere.js"));

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldStartWith("migrations/1-elsewhere.js is a link to a file outside the scripts folder");
    }

    [Theory]
    [InlineData("Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 0)")]
    [InlineData("new ShadowRealm().evaluate('Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 0)')")]
    public async Task Atomics_wait_cant_block_the_scripts_thread(string expression)
    {
        // With a timeout of 0 this would return 'timed-out'; with none it would block where cancellation can't reach.
        var outcome = await Evaluate($"let r; try {{ r = {expression}; }} catch (e) {{ r = String(e); }} export {{ r }};");

        outcome.ShouldContain("TypeError");
        outcome.ShouldContain("Atomics.wait cannot be used in this agent");
    }

    [Theory]
    [InlineData("'x'.repeat(2 ** 30)", "RangeError: Invalid string length")]
    [InlineData("new ArrayBuffer(2 ** 40)", "RangeError: Array buffer allocation failed")]
    [InlineData("new Array(2 ** 32)", "RangeError: Invalid array length 4294967296")]
    public async Task Very_large_allocations_fail_with_an_error_the_script_can_catch(string expression, string error)
    {
        (await Evaluate($"let r; try {{ r = {expression}; }} catch (e) {{ r = String(e); }} export {{ r }};")).ShouldBe(error);
    }

    [Fact]
    public async Task An_endless_loop_at_the_top_level_stops_when_the_run_is_cancelled()
    {
        // Discovery runs top-level code for every command, so this is `status` hanging until Ctrl+C.
        _folder.Write("migrations/1-forever.js", "while (true) {} export async function up() {}");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

        var load = new ScriptMigrationSource(_folder.Root).LoadAsync(cancellation.Token).AsTask();

        await Should.ThrowAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_regular_expression_that_backtracks_without_end_is_stopped()
    {
        // Cancellation is checked between steps, and one match is a single step, so a match has a time limit of its own.
        _folder.Write("migrations/1-backtracks.js", "/^(a+)+$/.test('a'.repeat(64) + 'b'); export async function up() {}");

        var load = _folder.LoadAsync();
        var error = await Should.ThrowAsync<ScriptException>(() => load.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));

        error.Message.ShouldStartWith("migrations/1-backtracks.js: a regular expression took longer than 10 seconds to match and was stopped.");
    }

    /// <summary>A folder next to the scripts folder whose name starts with the scripts folder's, holding the secret.</summary>
    private sealed class SiblingFolder : IDisposable
    {
        private readonly string _path;

        public SiblingFolder(string path)
        {
            _path = path;
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "secret.js"), $"export const secret = '{Secret}';");
        }

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
