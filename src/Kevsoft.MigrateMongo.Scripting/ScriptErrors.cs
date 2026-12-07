using System.Diagnostics.CodeAnalysis;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Translates errors between the script and .NET. A script's errors become <see cref="ScriptException"/>s naming the
/// file and line (relative to the root); .NET exceptions thrown by a native function become JavaScript errors the script
/// can catch, and a driver error that reaches the end of the script is rethrown as it was.
/// </summary>
internal sealed class ScriptErrors
{
    /// <summary>The most frames of a script's stack an error shows, as Node.js shows by default.</summary>
    public const int StackFrames = 10;

    private readonly ScriptEngine _engine;
    private readonly Dictionary<JsValue, Exception> _driverErrors = new(ReferenceEqualityComparer.Instance);
    private readonly JsValue _makeError;

    public ScriptErrors(ScriptEngine engine)
    {
        _engine = engine;
        _makeError = engine.Function(
            "(message, code, codeName) => { const e = new Error(message); if (code !== undefined) e.code = code; if (codeName !== undefined) e.codeName = codeName; return e; }");
    }

    /// <summary>Runs script code, turning what it throws into a <see cref="ScriptException"/> that names <paramref name="file"/>.</summary>
    public T Run<T>(string file, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (JavaScriptException e)
        {
            // Not wrapped: the message has the script's stack, and Jint's exception would repeat it, all of it.
            throw new ScriptException(Describe(file, e));
        }
        catch (ExecutionCanceledException)
        {
            throw new OperationCanceledException(_engine.Cancellation);
        }
        catch (JintException e)
        {
            // E.g. an import that's refused, whose message names the importing file by its full path.
            throw new ScriptException($"{file}: {RelativeLocation(e.Message)}", e);
        }
        catch (Acornima.ParseErrorException e)
        {
            throw new ScriptException($"{RelativeLocation(e.SourceFile ?? file)}:{e.LineNumber}:{e.Column + 1}: {e.Description}", e);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException e)
        {
            throw new ScriptException(
                $"{file}: a regular expression took longer than {ScriptEngine.RegexTimeout.TotalSeconds:0} seconds to match and was stopped. " +
                "It probably backtracks without end (nested quantifiers such as (a+)+); simplify it.", e);
        }
        catch (InsufficientExecutionStackException e)
        {
            // The parser checks the stack as it nests, so code nested deeper than the stack can take fails here rather
            // than ending the process. It doesn't say where.
            throw new ScriptException($"{file}: {ScriptSource.NestedTooDeeply}", e);
        }
    }

    /// <summary>Shortens the absolute file URIs Jint reports to paths relative to the root.</summary>
    public string RelativeLocation(string text)
    {
        var root = _engine.Root;
        var rootUri = new Uri(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar).AbsoluteUri;
        var relative = text.Replace(rootUri, "", StringComparison.OrdinalIgnoreCase)
            .Replace(root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
        return Path.DirectorySeparatorChar == '\\' ? relative.Replace('\\', '/') : relative;
    }

    /// <summary>
    /// A script's stack, ready to show: paths relative to the root, a frame repeated in a row (recursion) shown once with
    /// how many more times it came, and no more than <see cref="StackFrames"/> frames. Runaway recursion leaves thousands
    /// of frames, and an error's message is stored with the migration's history.
    /// </summary>
    public string Stack(string stack)
    {
        var text = RelativeLocation(stack.TrimEnd());
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var frames = text.Split(newline);
        var lines = new List<string>();
        var shown = 0;
        for (var i = 0; i < frames.Length;)
        {
            var frame = frames[i];
            var indent = frame[..(frame.Length - frame.TrimStart().Length)];
            if (shown == StackFrames)
            {
                lines.Add($"{indent}... {frames.Length - i} more frames");
                break;
            }

            var repeats = 1;
            while (i + repeats < frames.Length && frames[i + repeats] == frame)
            {
                repeats++;
            }

            lines.Add(frame);
            shown++;
            if (repeats > 1)
            {
                lines.Add($"{indent}... (the frame above {repeats - 1} more times)");
            }

            i += repeats;
        }

        return string.Join(newline, lines);
    }

    /// <summary>Defines a native function on <paramref name="target"/>; .NET exceptions it throws become JavaScript errors.</summary>
    public void Define(ObjectInstance target, string name, Func<JsValue[], JsValue> body) =>
        target.Set(name, new ClrFunction(_engine.Jint, name, (_, a) => Guard(() => body(a))));

    /// <summary>Defines a native method on <paramref name="target"/>, given <c>this</c>; .NET exceptions it throws become JavaScript errors.</summary>
    public void DefineMethod(ObjectInstance target, string name, Func<JsValue, JsValue[], JsValue> body) =>
        target.Set(name, new ClrFunction(_engine.Jint, name, (self, a) => Guard(() => body(self, a))));

    /// <summary>Runs native code, turning .NET exceptions into JavaScript errors the script can catch.</summary>
    public JsValue Guard(Func<JsValue> body)
    {
        try
        {
            return body();
        }
        catch (Exception e) when (e is not (JavaScriptException or JintException or OperationCanceledException))
        {
            throw new JavaScriptException(ToJavaScript(e));
        }
    }

    /// <summary>
    /// A JavaScript <c>Error</c> for a .NET exception. Driver errors carry their code like the Node.js driver's errors do
    /// (e.g. a duplicate key, 11000), and are remembered so <see cref="TryGetDriverError"/> can give back the original.
    /// </summary>
    public JsValue ToJavaScript(Exception e)
    {
        var (code, codeName) = e switch
        {
            MongoCommandException command => ((int?)command.Code, command.CodeName),
            MongoWriteException { WriteError: { } write } => (write.Code, null),
            MongoWriteException { WriteConcernError: { } concern } => (concern.Code, concern.CodeName),
            MongoBulkWriteException { WriteErrors: [var write, ..] } => (write.Code, null),
            MongoBulkWriteException { WriteConcernError: { } concern } => (concern.Code, concern.CodeName),
            _ => ((int?)null, (string?)null),
        };
        var error = _engine.Call(_makeError,
            new JsString(e.Message),
            code is { } c ? new JsNumber(c) : JsValue.Undefined,
            codeName is { Length: > 0 } name ? new JsString(name) : JsValue.Undefined);
        if (e is MongoException)
        {
            _driverErrors[error] = e;
        }

        return error;
    }

    /// <summary>The driver exception a JavaScript error was made from, so the runner sees it unchanged (and can retry it).</summary>
    public bool TryGetDriverError(JsValue error, [NotNullWhen(true)] out Exception? original) => _driverErrors.TryGetValue(error, out original);

    private string Describe(string file, JavaScriptException e)
    {
        var stack = e.JavaScriptStackTrace;
        var message = e.Error is ObjectInstance o && o.Get("message").IsString() && o.Get("name").IsString()
            ? $"{o.Get("name")}: {o.Get("message")}"
            : e.Message;
        if (string.IsNullOrWhiteSpace(stack))
        {
            var location = e.Location.SourceFile is { Length: > 0 } source ? $"{RelativeLocation(source)}:{e.Location.Start.Line}" : file;
            return $"{location}: {message}";
        }

        return $"{file}: {message}{Environment.NewLine}{Stack(stack)}";
    }
}
