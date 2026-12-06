using Jint;
using Jint.Native;
using Jint.Native.Object;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>Arguments and options shared by several operations, read from the documents and objects the runtime passes.</summary>
internal static class DriverOptions
{
    /// <summary>The <c>collection</c> an operation runs against.</summary>
    public static string CollectionName(ScriptEngine engine, JsValue arguments) =>
        arguments.NamedString("collection") ?? throw engine.TypeError("A collection name is required.");

    public static Collation? Collation(BsonDocument options) =>
        options.TryGetValue("collation", out var collation) ? MongoDB.Driver.Collation.FromBsonDocument(collation.AsBsonDocument) : null;

    public static List<ArrayFilterDefinition>? ArrayFilters(BsonDocument options) =>
        options.TryGetValue("arrayFilters", out var filters)
            ? filters.AsBsonArray.Select(f => (ArrayFilterDefinition)new BsonDocumentArrayFilterDefinition<BsonDocument>(f.AsBsonDocument)).ToList()
            : null;

    /// <summary>A collection's or command's tracking options (<c>{ label, captureStatement }</c>), as the runtime passes them.</summary>
    public static (string? Label, bool Capture) Tracking(JsValue options)
    {
        if (options is not ObjectInstance o)
        {
            return (null, true);
        }

        var label = o.Get("label");
        var capture = o.Get("captureStatement");
        return (label.IsUndefined() || label.IsNull() ? null : label.ToString(), capture.IsUndefined() || capture.AsBoolean());
    }

    public static TrackedCollection<BsonDocument> Track(MigrationContext context, string collection, JsValue tracking)
    {
        var (label, capture) = Tracking(tracking);
        return context.Track(context.Database.GetCollection<BsonDocument>(collection), label, capture);
    }

    public static TrackedDatabase Track(MigrationContext context, IMongoDatabase database, JsValue tracking)
    {
        var (label, capture) = Tracking(tracking);
        return context.Track(database, label, capture);
    }
}
