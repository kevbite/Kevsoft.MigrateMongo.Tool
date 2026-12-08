using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// One Jint engine, for one script file. This is the only place an <see cref="Engine"/> is created and its options are
/// set: modules load from under the root (see <see cref="SnapshotModuleLoader"/>), the run's cancellation stops a
/// script even in the middle of a loop, and a recursion that would overflow the stack throws a <c>RangeError</c>
/// (<c>Maximum call stack size exceeded</c>, as in Node.js) instead of ending the process with the migration lock still
/// held. How deep that is follows the stack of the thread the script runs on, which <see cref="ScriptThread"/> sizes.
/// Limits on what a script may use belong here too.
/// </summary>
internal sealed class ScriptEngine : IDisposable
{
    private readonly SnapshotModuleLoader _loader;

    public ScriptEngine(string root, CancellationToken cancellation)
    {
        Root = Path.GetFullPath(root);
        Cancellation = cancellation;
        _loader = new SnapshotModuleLoader(Root);
        Jint = new Engine(options =>
        {
            options.EnableModules(_loader);
            options.CancellationToken(cancellation);
            // Measures the stack that's left rather than counting calls, so it also catches recursion through getters,
            // `new`, coercions and callbacks, and the script can catch the error like any other.
            options.Constraints.StackOverflowGuard = true;

            // The sandbox (see "Trust model" in wiki/concepts/JavaScript-Runtime.md; SandboxTests pins each part). These
            // are Jint's defaults, set here so the boundary is stated where the engine is made and a change of default
            // can't widen it: no .NET types, objects or reflection, and no require() (CommonJS files get one that loads
            // only @kevsoft/migrate-mongo).
            options.Interop.Enabled = false;
            options.Interop.AllowGetType = false;
            options.Interop.AllowSystemReflection = false;
            options.Modules.RegisterRequire = false;
            // Not a default: Atomics.wait would block the script's thread where the run's cancellation can't stop it, and
            // a migration has no other thread to wait for.
            options.AgentCanSuspend = false;
            // Cancellation is checked between steps, so a regular expression that backtracks without end could otherwise
            // hold the thread for good. Ten seconds for one match is Jint's default, and far more than any sane one takes.
            options.Constraints.RegexTimeout = RegexTimeout;
        });
    }

    /// <summary>The longest one regular expression match may take before the script fails.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The engine itself, for the bridges that create JavaScript values and functions.</summary>
    public Engine Jint { get; }

    /// <summary>The scripts folder, as a full path. Scripts can only import files under it.</summary>
    public string Root { get; }

    /// <summary>Stops the script; the database calls it makes are cancelled with it.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>A function written in JavaScript, for what's simpler there (settling promises, making errors and dates).</summary>
    public JsValue Function(string source) => Jint.Evaluate(source);

    /// <summary>Calls a JavaScript function with <c>this</c> undefined.</summary>
    public JsValue Call(JsValue function, params JsValue[] arguments) => Jint.Invoke(function, JsValue.Undefined, arguments);

    /// <summary>A <c>TypeError</c> to throw at the script, e.g. for an argument of the wrong kind.</summary>
    public JavaScriptException TypeError(string message) => new(Jint.Intrinsics.TypeError, message);

    /// <summary>A plain object with these properties, in this order.</summary>
    public JsObject Object(params (string Name, JsValue Value)[] properties)
    {
        var o = new JsObject(Jint);
        foreach (var (name, value) in properties)
        {
            o.Set(name, value);
        }

        return o;
    }

    /// <summary>
    /// Makes the <c>@kevsoft/migrate-mongo</c> module importable, with the globals it and scripts use: <c>__mm</c>, the
    /// natives the module calls, and <c>console</c>.
    /// </summary>
    public void Install(JsObject natives, JsObject console)
    {
        Jint.SetValue("__mm", natives);
        Jint.SetValue("console", console);
        Jint.Modules.Add(ScriptModule.Name, ScriptModule.Runtime);
    }

    /// <summary>The <c>@kevsoft/migrate-mongo</c> module's exports.</summary>
    public ObjectInstance ImportRuntime() => Jint.Modules.Import(ScriptModule.Name);

    /// <summary>
    /// Imports a file under the root (given relative to it with forward slashes), running <paramref name="source"/>, which
    /// is already JavaScript, rather than what's on disk now. Files it imports are still read from disk. A file with no
    /// <c>import</c> or <c>export</c> runs as CommonJS.
    /// </summary>
    public ObjectInstance Import(string file, string source)
    {
        if (ScriptSource.IsCommonJs(source, file))
        {
            var specifier = CommonJsPrefix + file;
            Jint.Modules.Add(specifier, ScriptSource.WrapCommonJs(source));
            return Jint.Modules.Import(specifier);
        }

        _loader.Snapshot(Path.Combine(Root, file), source);
        return Jint.Modules.Import("./" + file);
    }

    /// <summary>What a CommonJS file's wrapper is registered as, followed by the file's path under the root.</summary>
    private const string CommonJsPrefix = "(commonjs)/";

    /// <summary>
    /// Whether a name (a specifier that isn't a path) is one of the modules this class registers: the runtime and the
    /// wrappers of CommonJS files. Scripts can't import any other name.
    /// </summary>
    public static bool IsRegistered(string name) =>
        name == ScriptModule.Name || name.StartsWith(CommonJsPrefix, StringComparison.Ordinal);

    public void Dispose() => Jint.Dispose();
}
