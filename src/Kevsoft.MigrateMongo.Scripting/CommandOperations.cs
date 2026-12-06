using Jint.Native;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Database commands, one handler each, run through the context's <see cref="TrackedDatabase"/> so they're recorded:
/// <c>command</c> against the migration's database and <c>adminCommand</c> against <c>admin</c>.
/// </summary>
internal sealed class CommandOperations(ScriptEngine engine, BsonMarshaller bson, EventLoop loop, MigrationContext context)
{
    public void Register(DatabaseOperations operations)
    {
        operations.Add("command", Command);
        operations.Add("adminCommand", AdminCommand);
    }

    /// <summary><c>{ command, tracking }</c></summary>
    private JsValue Command(JsValue arguments)
    {
        var command = bson.RequiredDocument(arguments.Named("command"), "command needs a command document.");
        var database = DriverOptions.Track(context, context.Database, arguments.Named("tracking"));
        return loop.Start(() => database.RunCommandAsync(command, cancellationToken: engine.Cancellation), bson.FromBson);
    }

    /// <summary><c>{ command, tracking }</c></summary>
    private JsValue AdminCommand(JsValue arguments)
    {
        var command = bson.RequiredDocument(arguments.Named("command"), "adminCommand needs a command document.");
        var database = DriverOptions.Track(context, context.Database.Client.GetDatabase("admin"), arguments.Named("tracking"));
        return loop.Start(() => database.RunCommandAsync(command, cancellationToken: engine.Cancellation), bson.FromBson);
    }
}
