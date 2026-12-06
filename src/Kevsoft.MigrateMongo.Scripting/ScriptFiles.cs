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
}
