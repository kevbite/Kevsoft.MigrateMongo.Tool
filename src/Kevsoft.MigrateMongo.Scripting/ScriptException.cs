namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>A script couldn't be loaded or failed while it ran. The message says which file and where.</summary>
internal sealed class ScriptException : MigrationSourceException
{
    /// <summary>Creates the exception with a default message.</summary>
    public ScriptException()
    {
    }

    /// <summary>Creates the exception with a message naming the file and position.</summary>
    public ScriptException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message naming the file and position, and the error that caused it.</summary>
    public ScriptException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
