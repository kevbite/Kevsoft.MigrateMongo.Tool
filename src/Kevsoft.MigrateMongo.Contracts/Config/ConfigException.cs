namespace Kevsoft.MigrateMongo.Config;

/// <summary>The configuration (<c>migrate-mongo.yaml</c>, options or arguments) is invalid or incomplete.</summary>
public sealed class ConfigException : Exception
{
    public ConfigException()
    {
    }

    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
