namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Runs script code on a thread of its own, with a stack of a known size. Jint runs on one thread and a script waits on
/// its database calls synchronously, so it can't borrow a thread-pool thread. And since the engine turns a recursion that
/// nearly exhausts the stack into a <c>RangeError</c> (see <see cref="ScriptEngine"/>), how deep a script may recurse
/// follows the stack it runs on: it's set here rather than left to whichever thread happened to call (a secondary
/// thread gets 1.5 MB on Linux, the main thread 8 MB). Type erasure runs here too, for the same reason.
/// </summary>
internal static class ScriptThread
{
    /// <summary>
    /// 16 MB: room for about 13,000 frames of a simple recursive function, more than Node.js allows by default (about
    /// 11,000), so a migration that recurses as deep as Node.js lets it still runs. Only the pages a script touches are
    /// committed.
    /// </summary>
    public const int StackSize = 16 * 1024 * 1024;

    /// <summary>Runs <paramref name="body"/> on a new script thread, completing with what it returns or throws.</summary>
    public static Task<T> Run<T>(Func<T> body, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(body());
            }
            catch (OperationCanceledException e)
            {
                completion.SetCanceled(e.CancellationToken);
            }
            catch (Exception e)
            {
                completion.SetException(e);
            }
        }, StackSize)
        {
            IsBackground = true,
            Name = "migrate-mongo script",
        };
        thread.Start();
        return completion.Task;
    }

    /// <inheritdoc cref="Run{T}(Func{T}, CancellationToken)"/>
    public static Task Run(Action body, CancellationToken cancellationToken) =>
        Run(() =>
        {
            body();
            return true;
        }, cancellationToken);
}
