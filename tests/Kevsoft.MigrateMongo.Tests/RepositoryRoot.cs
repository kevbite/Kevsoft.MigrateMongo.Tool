namespace Kevsoft.MigrateMongo.Tests;

/// <summary>The checkout the tests run from, for tests that read files in the repository.</summary>
internal static class RepositoryRoot
{
    public static string Path { get; } = Find();

    private static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "Kevsoft.MigrateMongo.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Couldn't find the repository root (Kevsoft.MigrateMongo.slnx).");
    }
}
