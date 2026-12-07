using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Kevsoft.MigrateMongo.Tool;

internal static class ToolInfo
{
    /// <summary>MongoDB.Driver version written into newly scaffolded projects.</summary>
    public static string DefaultDriverVersion { get; } =
        typeof(ToolInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "Kevsoft.MigrateMongo.DefaultMongoDriverVersion").Value!;

    public static string Version { get; } =
        typeof(ToolInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>
    /// <c>aot</c> for the Native AOT build, otherwise the .NET runtime it runs on. Not from
    /// <see cref="System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"/>: every build turns that off, the
    /// JIT one included (as <c>PublishAot</c> does, so it behaves like the native one). Nothing is JIT-compiled in the native
    /// build, while on the JIT the tool's own code has been by the time this runs.
    /// </summary>
    public static string Mode => JitInfo.GetCompiledMethodCount() == 0 ? "aot" : $".NET {Environment.Version}";

    public static string Description => $"migrate-mongo/{Version} ({RuntimeInformation.RuntimeIdentifier}; {Mode})";
}
