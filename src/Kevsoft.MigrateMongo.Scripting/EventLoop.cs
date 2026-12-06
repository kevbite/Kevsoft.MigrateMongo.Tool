using System.Runtime.ExceptionServices;
using Jint.Native;
using Jint.Native.Promise;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The script's event loop. A database call starts after the previous one finishes, so a session is never used
/// concurrently, and returns a promise that settles on the script's thread while <see cref="Await"/> pumps the loop.
/// Database calls are the only thing a script can wait for: the runtime has no timers or I/O of its own.
/// </summary>
internal sealed class EventLoop
{
    private readonly ScriptEngine _engine;
    private readonly ScriptErrors _errors;
    private readonly Func<JsValue, string> _format;
    private readonly List<(Task Task, Action Settle)> _pending = [];
    private readonly Dictionary<JsValue, JsValue> _unhandled = new(ReferenceEqualityComparer.Instance);
    private readonly JsValue _settle;
    private Task _last = Task.CompletedTask;

    /// <param name="engine">The script's engine.</param>
    /// <param name="errors">Turns failed calls into JavaScript errors.</param>
    /// <param name="format">Describes a value for an error message (an unhandled rejection's reason).</param>
    public EventLoop(ScriptEngine engine, ScriptErrors errors, Func<JsValue, string> format)
    {
        _engine = engine;
        _errors = errors;
        _format = format;
        _settle = engine.Function("(p, ok, fail) => { Promise.resolve(p).then(ok, fail); }");
        engine.Jint.Advanced.PromiseRejectionTracker += (_, e) =>
        {
            if (e.Operation == PromiseRejectionOperation.Reject)
            {
                _unhandled[e.Promise] = e.Value ?? JsValue.Undefined;
            }
            else
            {
                _unhandled.Remove(e.Promise);
            }
        };
    }

    /// <summary>
    /// Starts <paramref name="operation"/> after the previous one finishes and returns a promise that settles (on the
    /// script's thread, in <see cref="Await"/>) with what <paramref name="map"/> makes of the result.
    /// </summary>
    public JsValue Start<T>(Func<Task<T>> operation, Func<T, JsValue> map)
    {
        var cancellation = _engine.Cancellation;
        // LazyCancellation: a cancelled call still waits for the one before it, so _last only finishes when they all have.
        var task = _last.ContinueWith(_ => operation(), cancellation, TaskContinuationOptions.LazyCancellation, TaskScheduler.Default).Unwrap();
        _last = task.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        var (promise, resolve, reject) = _engine.Jint.Advanced.RegisterPromise();
        _pending.Add((task, () =>
        {
            if (task.IsCompletedSuccessfully)
            {
                resolve(_errors.Guard(() => map(task.Result)));
            }
            else
            {
                reject(_errors.ToJavaScript(task.Exception?.GetBaseException() ?? new OperationCanceledException(cancellation)));
            }
        }
        ));
        return promise;
    }

    /// <summary>
    /// Runs the loop until <paramref name="value"/> (usually a promise) settles and, if it fulfils, until every outstanding
    /// database call has settled too, then returns what it settled with. A rejection nothing handled fails it.
    /// </summary>
    public JsValue Await(string file, JsValue value)
    {
        var done = false;
        var result = JsValue.Undefined;
        JsValue? error = null;
        var ok = new ClrFunction(_engine.Jint, "ok", (_, a) => { done = true; result = a.Arg(0); return JsValue.Undefined; });
        var fail = new ClrFunction(_engine.Jint, "fail", (_, a) => { done = true; error = a.Arg(0); return JsValue.Undefined; });
        _engine.Call(_settle, value, ok, fail);
        _engine.Jint.Advanced.ProcessTasks();

        // Calls that weren't awaited are settled too, so their callbacks run and their failures are seen.
        while (!done || (error is null && _pending.Count > 0))
        {
            if (_pending.Count == 0)
            {
                throw new JavaScriptException(_engine.Jint.Intrinsics.Error,
                    "The script is waiting for something that will never finish. Only database calls can be awaited.");
            }

            var finished = Task.WhenAny(_pending.Select(p => p.Task)).GetAwaiter().GetResult();
            var index = _pending.FindIndex(p => p.Task == finished);
            var pending = _pending[index];
            _pending.RemoveAt(index);
            pending.Settle();
            _engine.Jint.Advanced.ProcessTasks();
        }

        _engine.Cancellation.ThrowIfCancellationRequested();
        if (error is null && _unhandled.Count > 0)
        {
            error = _unhandled.Values.First();
            if (!_errors.TryGetDriverError(error, out _))
            {
                throw new ScriptException($"{file}: a promise was rejected and nothing handled it (is a call missing an await?): {_format(error)}");
            }
        }

        if (error is not null)
        {
            if (_errors.TryGetDriverError(error, out var original))
            {
                // Rethrown as it is, so the runner still sees e.g. a transient transaction error and retries.
                ExceptionDispatchInfo.Capture(original).Throw();
            }

            throw new JavaScriptException(error);
        }

        return result;
    }

    /// <summary>Blocks until every database call the script started has finished, whether or not anything awaited it.</summary>
    public void WaitForCalls() => _last.GetAwaiter().GetResult();
}
