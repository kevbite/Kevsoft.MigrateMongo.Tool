namespace Kevsoft.MigrateMongo;

/// <summary>
/// An <see cref="IMigrationSource"/> couldn't load its migrations or collection definitions. The message is meant for
/// the user as is: runners report it without the exception type.
/// </summary>
public class MigrationSourceException : Exception
{
    public MigrationSourceException()
    {
    }

    public MigrationSourceException(string message) : base(message)
    {
    }

    public MigrationSourceException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
