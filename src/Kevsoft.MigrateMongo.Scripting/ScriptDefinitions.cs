using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Replays a collection or view definition built by the script runtime's <c>collection()</c> / <c>view()</c> (already
/// converted to BSON) onto the C# builders, so it's checked, rendered and applied exactly like a C# definition.
/// </summary>
internal static class ScriptDefinitions
{
    public static CollectionDescriptor ToDescriptor(BsonDocument definition, string origin)
    {
        var name = definition["name"].AsString;
        return definition["kind"].AsString switch
        {
            "collection" => CollectionDescriptor.Create(name, ScriptFiles.SourceName, origin, builder => Collection(builder, definition, origin)),
            "view" => CollectionDescriptor.CreateView(name, definition["on"].AsString, ScriptFiles.SourceName, origin, builder => View(builder, definition, origin)),
            var kind => throw new ScriptException($"{origin}: unknown definition kind '{kind}'."),
        };
    }

    internal static void Collection(CollectionBuilder<BsonDocument> builder, BsonDocument definition, string origin)
    {
        try
        {
            Indexes(builder.Indexes, definition["indexes"].AsBsonDocument);
            SearchIndexes(builder.SearchIndexes, definition["searchIndexes"].AsBsonDocument);
            Options(builder.Options, definition["options"].AsBsonDocument);
            Validator(builder.Validator, definition["validator"].AsBsonDocument);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or InvalidCastException)
        {
            throw new ScriptException($"{origin}: collection '{builder.Name}': {e.Message}", e);
        }
    }

    internal static void View(ViewBuilder<BsonDocument> builder, BsonDocument definition, string origin)
    {
        try
        {
            if (Value(definition, "pipeline") is { } pipeline)
            {
                builder.Pipeline(pipeline.AsBsonArray.Select(s => s.AsBsonDocument));
            }

            if (Value(definition, "collation") is { } collation)
            {
                builder.Collation(MongoDB.Driver.Collation.FromBsonDocument(collation.AsBsonDocument));
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or InvalidCastException)
        {
            throw new ScriptException($"{origin}: view '{builder.Name}': {e.Message}", e);
        }
    }

    private static void Indexes(IndexesBuilder<BsonDocument> indexes, BsonDocument definition)
    {
        indexes.Prune = Enum<IndexPrune>(definition, "prune");
        indexes.OnRebuild = Enum<IndexRebuild>(definition, "onRebuild");
        foreach (var pattern in definition["ignored"].AsBsonArray)
        {
            indexes.Ignore(pattern.AsString);
        }

        foreach (var index in definition["declared"].AsBsonArray.Select(i => i.AsBsonDocument))
        {
            indexes.Add(
                new BsonDocumentIndexKeysDefinition<BsonDocument>(index["keys"].AsBsonDocument),
                IndexOptions(index["options"].AsBsonDocument),
                Enum<IndexRebuild>(index, "onRebuild"));
        }
    }

    /// <summary>The index options <see cref="IndexOptions"/> reads, as the runtime passes them; see <see cref="ScriptApi.IndexOptions"/>.</summary>
    internal static IEnumerable<string> IndexOptionNames => IndexOptionSetters.Keys;

    private static readonly Dictionary<string, Action<CreateIndexOptions<BsonDocument>, BsonValue>> IndexOptionSetters = new(StringComparer.Ordinal)
    {
        ["name"] = (o, v) => o.Name = v.AsString,
        ["unique"] = (o, v) => o.Unique = v.ToBoolean(),
        ["sparse"] = (o, v) => o.Sparse = v.ToBoolean(),
        ["hidden"] = (o, v) => o.Hidden = v.ToBoolean(),
        ["expireAfterSeconds"] = (o, v) => o.ExpireAfter = TimeSpan.FromSeconds(v.ToDouble()),
        ["partialFilterExpression"] = (o, v) => o.PartialFilterExpression = new BsonDocumentFilterDefinition<BsonDocument>(v.AsBsonDocument),
        ["collation"] = (o, v) => o.Collation = MongoDB.Driver.Collation.FromBsonDocument(v.AsBsonDocument),
        ["weights"] = (o, v) => o.Weights = v.AsBsonDocument,
        ["default_language"] = (o, v) => o.DefaultLanguage = v.AsString,
        ["language_override"] = (o, v) => o.LanguageOverride = v.AsString,
        ["textIndexVersion"] = (o, v) => o.TextIndexVersion = v.ToInt32(),
        ["2dsphereIndexVersion"] = (o, v) => o.SphereIndexVersion = v.ToInt32(),
        ["bits"] = (o, v) => o.Bits = v.ToInt32(),
        ["min"] = (o, v) => o.Min = v.ToDouble(),
        ["max"] = (o, v) => o.Max = v.ToDouble(),
        ["wildcardProjection"] = (o, v) => o.WildcardProjection = new BsonDocumentProjectionDefinition<BsonDocument>(v.AsBsonDocument),
        ["storageEngine"] = (o, v) => o.StorageEngine = v.AsBsonDocument,
    };

    private static CreateIndexOptions<BsonDocument> IndexOptions(BsonDocument options)
    {
        var result = new CreateIndexOptions<BsonDocument>();
        foreach (var option in options.Where(o => !o.Value.IsBsonNull))
        {
            var set = IndexOptionSetters.GetValueOrDefault(option.Name) ?? throw new ArgumentException($"Unknown index option '{option.Name}'.");
            set(result, option.Value);
        }

        return result;
    }

    private static void SearchIndexes(SearchIndexesBuilder<BsonDocument> searchIndexes, BsonDocument definition)
    {
        searchIndexes.Prune = Enum<SearchIndexPrune>(definition, "prune");
        foreach (var pattern in definition["ignored"].AsBsonArray)
        {
            searchIndexes.Ignore(pattern.AsString);
        }

        foreach (var index in definition["declared"].AsBsonArray.Select(i => i.AsBsonDocument))
        {
            var name = Value(index, "name") is BsonString s ? s.Value : throw new ArgumentException("A search index needs a name.");
            var body = Value(index, "definition") as BsonDocument ?? throw new ArgumentException($"Search index '{name}' needs a definition object.");
            if (index["type"].AsString == "vectorSearch")
            {
                searchIndexes.AddVector(name, body);
            }
            else
            {
                searchIndexes.Add(name, body);
            }
        }
    }

    private static void Options(CollectionOptionsBuilder<BsonDocument> options, BsonDocument definition)
    {
        options.OnUnchangeable = Enum<UnchangeableOption>(definition, "onUnchangeable");
        options.OnConvertToCapped = Enum<ConvertToCapped>(definition, "onConvertToCapped");

        if (Value(definition, "capped") is BsonDocument capped)
        {
            var maxSize = Value(capped, "maxSize") ?? throw new ArgumentException("capped needs a maxSize (bytes).");
            options.Capped(maxSize.ToInt64(), Value(capped, "maxDocuments")?.ToInt64());
        }

        if (Value(definition, "timeSeries") is BsonDocument timeSeries)
        {
            var time = Value(timeSeries, "time") is BsonString t ? t.Value : throw new ArgumentException("timeSeries needs the time field's name.");
            var meta = Value(timeSeries, "meta")?.AsString;
            var span = Value(timeSeries, "bucketMaxSpan");
            var rounding = Value(timeSeries, "bucketRounding");
            if (span is not null || rounding is not null)
            {
                if (span is null || rounding is null || Value(timeSeries, "granularity") is not null)
                {
                    throw new ArgumentException("timeSeries takes a granularity, or both bucketMaxSpan and bucketRounding.");
                }

                options.TimeSeries(time, meta, TimeSpan.FromSeconds(span.ToDouble()), TimeSpan.FromSeconds(rounding.ToDouble()));
            }
            else
            {
                options.TimeSeries(time, meta, Enum<TimeSeriesGranularity>(timeSeries, "granularity"));
            }
        }

        if (Value(definition, "expireAfter") is { } expireAfter)
        {
            options.ExpireAfter(TimeSpan.FromSeconds(expireAfter.ToDouble()));
        }

        if (Value(definition, "clustered") is BsonDocument clustered)
        {
            options.Clustered(
                Value(clustered, "name")?.AsString,
                Value(clustered, "expireAfter") is { } after ? TimeSpan.FromSeconds(after.ToDouble()) : null);
        }

        if (Value(definition, "collation") is { } collation)
        {
            options.Collation(MongoDB.Driver.Collation.FromBsonDocument(collation.AsBsonDocument));
        }

        if (Value(definition, "changeStreamPreAndPostImages") is { } images)
        {
            options.ChangeStreamPreAndPostImages(images.ToBoolean());
        }
    }

    private static void Validator(ValidatorBuilder validator, BsonDocument definition)
    {
        if (Value(definition, "jsonSchema") is { } schema)
        {
            validator.JsonSchema(schema as BsonDocument ?? throw new ArgumentException("validator.jsonSchema needs an object."));
        }

        if (Enum<ValidationLevel>(definition, "level") is { } level)
        {
            validator.Level(level);
        }

        if (Enum<ValidationAction>(definition, "action") is { } action)
        {
            validator.Action(action);
        }
    }

    private static BsonValue? Value(BsonDocument document, string name) =>
        document.TryGetValue(name, out var value) && !value.IsBsonNull ? value : null;

    /// <summary>Script values are the enum members' names in camelCase ('errorAndLog'); see <see cref="ScriptApi"/>.</summary>
    private static TEnum? Enum<TEnum>(BsonDocument document, string name)
        where TEnum : struct, Enum =>
        Value(document, name) is BsonString s
            ? ScriptApi.Parse<TEnum>(s.Value) ?? throw new ArgumentException($"'{s.Value}' isn't a valid {name}.")
            : null;
}
