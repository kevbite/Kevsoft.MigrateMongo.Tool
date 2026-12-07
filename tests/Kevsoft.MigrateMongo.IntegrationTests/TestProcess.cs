using System.Diagnostics;
using System.Runtime.Versioning;

namespace Kevsoft.MigrateMongo.IntegrationTests;

/// <summary>
/// This project targets more than one framework, and <c>dotnet test</c> runs each framework's tests in a process of its
/// own, at the same time. These keep those processes out of each other's way where they share something.
/// </summary>
internal static class TestProcess
{
    /// <summary>The target framework these tests were built for, e.g. <c>net10.0</c>.</summary>
    public static string TargetFramework { get; } =
        AppContext.TargetFrameworkName is { } name ? $"net{new FrameworkName(name).Version}" : "unknown";

    /// <summary>
    /// Waits for an exclusive lock on <paramref name="path"/> and holds it until the returned stream is disposed. It's
    /// the operating system's lock, so it goes when the process does. A cancelled test run (<c>dotnet test --timeout</c>)
    /// stops the wait.
    /// </summary>
    public static async Task<FileStream> LockAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waiting.Elapsed < timeout)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }
}
