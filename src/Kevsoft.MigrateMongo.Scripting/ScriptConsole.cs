using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.IO;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// <c>console</c> and <c>context.logger</c>: they write to the migration's log, formatting values as the Node.js
/// console would show them (documents as relaxed extended JSON, errors with their stack). Without a logger (while
/// scripts are only being discovered) they write nothing.
/// </summary>
internal sealed class ScriptConsole(ScriptEngine engine, ScriptErrors errors, BsonMarshaller bson, ILogger? logger)
{
    private static readonly JsonWriterSettings LogJson = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson, Indent = false };

    private static readonly (string Name, LogLevel Level)[] Levels =
    [
        ("log", LogLevel.Information), ("info", LogLevel.Information), ("debug", LogLevel.Debug),
        ("warn", LogLevel.Warning), ("error", LogLevel.Error),
    ];

    /// <summary>A new logger object: <c>log</c>, <c>info</c>, <c>debug</c>, <c>warn</c> and <c>error</c>.</summary>
    public JsObject Create()
    {
        var console = new JsObject(engine.Jint);
        foreach (var (name, level) in Levels)
        {
            errors.Define(console, name, a =>
            {
                if (logger is not null && logger.IsEnabled(level))
                {
                    var text = string.Join(" ", a.Select(Format));
                    Log.Message(logger, level, text);
                }

                return JsValue.Undefined;
            });
        }

        return console;
    }

    /// <summary>A value as text: strings as they are, errors with their stack, anything else as relaxed extended JSON.</summary>
    public string Format(JsValue value)
    {
        if (value.IsString())
        {
            return value.AsString();
        }

        if (value is ObjectInstance o && o.Get("stack") is { } stack && stack.IsString() && value is not BsonBox)
        {
            // Jint's stack has only the frames, where V8's starts with "Name: message".
            return $"{TypeConverter.ToString(o.Get("name"))}: {TypeConverter.ToString(o.Get("message"))}\n{errors.RelativeLocation(stack.AsString().TrimEnd())}";
        }

        try
        {
            return bson.ToBson(value) switch
            {
                BsonString s => s.Value,
                var document => document.ToJson(LogJson),
            };
        }
        catch (JavaScriptException)
        {
            return value.ToString();
        }
    }
}

internal static partial class Log
{
    [LoggerMessage(Message = "{Message}")]
    public static partial void Message(ILogger logger, LogLevel level, string message);
}
