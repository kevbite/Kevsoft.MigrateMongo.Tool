namespace Kevsoft.MigrateMongo.Config;

/// <summary>The configuration (<c>migrate-mongo.yaml</c>, options or arguments) is invalid or incomplete.</summary>
public sealed class ConfigException : Exception
{
    /// <summary>Creates the exception with a default message.</summary>
    public ConfigException()
    {
    }

    /// <summary>Creates the exception with a message for the user.</summary>
    public ConfigException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message for the user and the error that caused it.</summary>
    public ConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
