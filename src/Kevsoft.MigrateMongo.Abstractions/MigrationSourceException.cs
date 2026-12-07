namespace Kevsoft.MigrateMongo;

/// <summary>
/// An <see cref="IMigrationSource"/> couldn't load its migrations or collection definitions. The message is meant for
/// the user as is: runners report it without the exception type.
/// </summary>
public class MigrationSourceException : Exception
{
    /// <summary>Creates the exception with a default message.</summary>
    public MigrationSourceException()
    {
    }

    /// <summary>Creates the exception with a message for the user.</summary>
    public MigrationSourceException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message for the user and the error that caused it.</summary>
    public MigrationSourceException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
