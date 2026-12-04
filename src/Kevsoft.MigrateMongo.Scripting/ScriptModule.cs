using System.Collections.Concurrent;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The <c>@kevsoft/migrate-mongo</c> module that scripts import. Its types for editors and type checking are in the
/// npm package of the same name.
/// </summary>
public static class ScriptModule
{
    /// <summary>The specifier scripts import the API from.</summary>
    public const string Name = "@kevsoft/migrate-mongo";

    private static readonly ConcurrentDictionary<string, string> Resources = new();

    internal static string Runtime => Read("migrate-mongo.js");

    private static string Read(string name) => Resources.GetOrAdd(name, static n =>
    {
        using var stream = typeof(ScriptModule).Assembly.GetManifestResourceStream(n)
                           ?? throw new InvalidOperationException($"Embedded resource {n} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
}
