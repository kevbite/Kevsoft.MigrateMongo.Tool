namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The layout of a scripts folder and the kinds of file in it, shared by everything that reads scripts (the source,
/// the module loader, the definitions) and by the tool's scaffolding. It depends on nothing else in the project.
/// </summary>
internal static class ScriptFiles
{
    /// <summary>The <see cref="MigrationDescriptor.Source"/> of script migrations and definitions.</summary>
    public const string SourceName = "js";

    /// <summary>The folder (under the root) migrations are read from.</summary>
    public const string MigrationsFolder = "migrations";

    /// <summary>The folder (under the root) collection and view definitions are read from.</summary>
    public const string CollectionsFolder = "collections";

    /// <summary>
    /// Whether a file name is a script that's discovered as a migration or definition: <c>.js</c>, <c>.ts</c> or
    /// <c>.mts</c>, but not a <c>.d.ts</c> declaration file.
    /// </summary>
    public static bool IsScript(string fileName) =>
        fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || IsTypeScript(fileName);

    /// <summary>
    /// Whether a file name is TypeScript (<c>.ts</c> or <c>.mts</c>, but not a <c>.d.ts</c> declaration file). TypeScript
    /// runs with its types replaced by spaces, so errors point at the right line and column of the <c>.ts</c> file. Syntax
    /// that generates code (enums, namespaces with values, parameter properties, ...) isn't supported.
    /// </summary>
    public static bool IsTypeScript(string fileName) =>
        (fileName.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".mts", StringComparison.OrdinalIgnoreCase))
        && !fileName.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)
        && !fileName.EndsWith(".d.mts", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="path"/> is inside <paramref name="root"/> once symbolic links and junctions are followed,
    /// so a link in the scripts folder can't hand a script a file from outside it. Both are compared as real paths
    /// (<see cref="RealPath"/>), so a scripts folder that is itself reached through a link still works. A path that can't
    /// be resolved (a loop of links) is not inside.
    /// </summary>
    public static bool IsInside(string root, string path) =>
        RealPath(root) is { } realRoot && RealPath(path) is { } realPath
        && (realPath.Equals(realRoot, PathComparison)
            || realPath.StartsWith(realRoot.EndsWith(Path.DirectorySeparatorChar) ? realRoot : realRoot + Path.DirectorySeparatorChar, PathComparison));

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The most links followed resolving one path, as Linux allows (<c>MAXSYMLINKS</c>); more is taken to be a loop.</summary>
    private const int MaxLinks = 40;

    /// <summary>
    /// The path with every symbolic link and junction along it followed, one part at a time as the operating system does
    /// (a <c>..</c> after a link leaves the link's target, not the link), or <see langword="null"/> when the links loop.
    /// Parts that don't exist are kept as they are.
    /// </summary>
    internal static string? RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var real = Path.GetPathRoot(full)!;
        var parts = new LinkedList<string>(Split(full[real.Length..]));
        var links = 0;
        while (parts.First is { } first)
        {
            parts.RemoveFirst();
            var part = first.Value;
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                real = Path.GetDirectoryName(real) ?? real;
                continue;
            }

            var next = Path.Combine(real, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is not { } target)
            {
                real = next;
                continue;
            }

            if (++links > MaxLinks)
            {
                return null;
            }

            // The target's parts are resolved in place of the link's: from the root for an absolute target, otherwise
            // from the folder the link is in.
            if (Path.GetPathRoot(target) is { Length: > 0 } targetRoot)
            {
                real = targetRoot;
                target = target[targetRoot.Length..];
            }

            foreach (var targetPart in Split(target).Reverse())
            {
                parts.AddFirst(targetPart);
            }
        }

        return real;
    }

    private static string[] Split(string path) =>
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
}
