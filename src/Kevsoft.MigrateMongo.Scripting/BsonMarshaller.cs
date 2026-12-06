using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using MongoDB.Bson;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>A BSON value JavaScript has no type for (ObjectId, Decimal128, Long, UUID, ...), carried through as-is.</summary>
internal sealed class BsonBox(Engine engine, BsonValue value) : ObjectInstance(engine)
{
    public BsonValue Value { get; } = value;
}

/// <summary>
/// Converts values between JavaScript and BSON the way the Node.js driver does, by hand rather than by reflection so it
/// works under Native AOT. BSON types JavaScript has no equivalent for travel as <see cref="BsonBox"/>es.
/// </summary>
internal sealed class BsonMarshaller
{
    /// <summary><c>Number.MAX_SAFE_INTEGER</c>: larger integers can't be held exactly by a JavaScript number.</summary>
    private const long MaxSafeInteger = 9007199254740991;

    private readonly ScriptEngine _engine;
    private readonly JsValue _makeDate;
    private readonly JsValue _setPrototype;
    private readonly JsObject _boxPrototype;

    public BsonMarshaller(ScriptEngine engine, ScriptErrors errors)
    {
        _engine = engine;
        _makeDate = engine.Function("ms => new Date(ms)");
        _setPrototype = engine.Function("(o, p) => Object.setPrototypeOf(o, p)");
        _boxPrototype = BoxPrototype(errors);
    }

    /// <summary>
    /// JavaScript to BSON: whole numbers in the 32-bit range become Int32 and other numbers Double, as the Node.js driver
    /// stores them; BigInt becomes Int64, Date a UTC date, RegExp a regular expression; <c>undefined</c> properties are left out.
    /// </summary>
    public BsonValue ToBson(JsValue value) => ToBson(value, 0);

    /// <summary>
    /// BSON to JavaScript, as the Node.js driver returns it: Int64 becomes a number when it's a safe integer (and stays a
    /// <c>Long</c> otherwise, so it isn't rounded), dates a Date, and BSON types JavaScript has no equivalent for keep their type.
    /// </summary>
    public JsValue FromBson(BsonValue value) => value.BsonType switch
    {
        BsonType.Document => FromDocument(value.AsBsonDocument),
        BsonType.Array => new JsArray(_engine.Jint, value.AsBsonArray.Select(FromBson).ToArray()),
        BsonType.Int32 => new JsNumber(value.AsInt32),
        BsonType.Int64 => value.AsInt64 is >= -MaxSafeInteger and <= MaxSafeInteger ? new JsNumber(value.AsInt64) : Box(value),
        BsonType.Double => new JsNumber(value.AsDouble),
        BsonType.String => new JsString(value.AsString),
        BsonType.Boolean => value.AsBoolean ? JsBoolean.True : JsBoolean.False,
        BsonType.Null or BsonType.Undefined => JsValue.Null,
        BsonType.DateTime => Date(value.AsBsonDateTime.MillisecondsSinceEpoch),
        _ => Box(value),
    };

    /// <summary>A JavaScript <c>Date</c>.</summary>
    public JsValue Date(long millisecondsSinceEpoch) => _engine.Call(_makeDate, new JsNumber(millisecondsSinceEpoch));

    /// <summary>A BSON value as a JavaScript object with the BSON types' methods (<c>toString</c>, <c>equals</c>, ...).</summary>
    public BsonBox Box(BsonValue value)
    {
        var box = new BsonBox(_engine.Jint, value);
        _engine.Call(_setPrototype, box, _boxPrototype);
        return box;
    }

    /// <summary>An optional document: <c>undefined</c> or <c>null</c> is <c>{}</c>, anything but an object fails.</summary>
    public BsonDocument Document(JsValue value, string what) => value.IsUndefined() || value.IsNull()
        ? []
        : ToBson(value) as BsonDocument ?? throw _engine.TypeError($"{what} must be an object.");

    /// <summary>
    /// A document the operation can't do without. A missing one fails rather than becoming <c>{}</c>, which would turn a
    /// filter into "every document" or a replacement into an empty document.
    /// </summary>
    public BsonDocument RequiredDocument(JsValue value, string what) => value.IsUndefined() || value.IsNull()
        ? throw _engine.TypeError(what)
        : Document(value, what);

    /// <summary>A filter the operation can't do without; <c>{}</c> has to be passed to match every document.</summary>
    public BsonDocument RequiredFilter(JsValue value, string kind) =>
        RequiredDocument(value, $"{kind} needs a filter; pass {{}} to match every document.");

    /// <summary>An array of documents, such as a pipeline.</summary>
    public List<BsonDocument> Documents(JsValue value, string what) =>
        ToBson(value) is BsonArray array && array.All(d => d is BsonDocument)
            ? array.Select(d => d.AsBsonDocument).ToList()
            : throw _engine.TypeError($"{what} must be an array of objects.");

    private BsonValue ToBson(JsValue value, int depth)
    {
        if (depth > 100)
        {
            throw _engine.TypeError("The value is nested too deeply (or refers to itself) to store in MongoDB.");
        }

        switch (value)
        {
            case BsonBox box:
                return box.Value;
            case JsDate date:
                return double.IsNaN(date.DateValue)
                    ? throw _engine.TypeError("An invalid Date can't be stored in MongoDB.")
                    : new BsonDateTime((long)date.DateValue);
            case JsRegExp regex:
                // Only i, m and s mean the same to MongoDB; it rejects JavaScript-only flags such as g, y and d.
                return new BsonRegularExpression(regex.Source, new string("ims".Where(regex.Flags.Contains).ToArray()));
        }

        if (value.IsUndefined() || value.IsNull())
        {
            return BsonNull.Value;
        }

        if (value.IsBoolean())
        {
            return (BsonBoolean)value.AsBoolean();
        }

        if (value.IsString())
        {
            return new BsonString(value.AsString());
        }

        if (value.IsNumber())
        {
            var d = value.AsNumber();
            return d % 1 == 0 && d is >= int.MinValue and <= int.MaxValue && !(d == 0 && double.IsNegative(d))
                ? new BsonInt32((int)d)
                : new BsonDouble(d);
        }

        if (value.IsBigInt())
        {
            return new BsonInt64((long)TypeConverter.ToBigInt(value));
        }

        if (value.IsArray())
        {
            var array = value.AsArray();
            var result = new BsonArray();
            for (uint i = 0; i < array.Length; i++)
            {
                result.Add(ToBson(array.Get(i), depth + 1));
            }

            return result;
        }

        if (value is ObjectInstance o && !value.IsCallable())
        {
            var document = new BsonDocument();
            foreach (var key in o.GetOwnPropertyKeys(Types.String))
            {
                if (o.GetOwnProperty(key).Enumerable && o.Get(key) is var item && !item.IsUndefined())
                {
                    document[key.ToString()] = ToBson(item, depth + 1);
                }
            }

            return document;
        }

        throw _engine.TypeError($"{(value.IsCallable() ? "A function" : value.ToString())} can't be stored in MongoDB.");
    }

    private JsObject FromDocument(BsonDocument document)
    {
        var o = new JsObject(_engine.Jint);
        foreach (var element in document)
        {
            o.Set(element.Name, FromBson(element.Value));
        }

        return o;
    }

    private JsObject BoxPrototype(ScriptErrors errors)
    {
        var prototype = new JsObject(_engine.Jint);
        errors.DefineMethod(prototype, "toString", (self, _) => new JsString(Describe(Unbox(self))));
        errors.DefineMethod(prototype, "toJSON", (self, _) => new JsString(Describe(Unbox(self))));
        errors.DefineMethod(prototype, "toHexString", (self, _) => new JsString(Unbox(self).AsObjectId.ToString()));
        errors.DefineMethod(prototype, "getTimestamp", (self, _) =>
            Date(new DateTimeOffset(Unbox(self).AsObjectId.CreationTime).ToUnixTimeMilliseconds()));
        errors.DefineMethod(prototype, "toNumber", (self, _) => Unbox(self) switch
        {
            BsonInt64 l => new JsNumber(l.Value),
            BsonDecimal128 d => new JsNumber((double)d.Value),
            var other => throw _engine.TypeError($"A {other.BsonType} has no number value."),
        });
        errors.DefineMethod(prototype, "equals", (self, a) => a.Length > 0 && a[0] is BsonBox other && other.Value.Equals(Unbox(self))
            ? JsBoolean.True
            : JsBoolean.False);
        return prototype;

        static string Describe(BsonValue value) => value switch
        {
            BsonBinaryData { SubType: BsonBinarySubType.UuidStandard } uuid => uuid.ToGuid(GuidRepresentation.Standard).ToString(),
            BsonBinaryData binary => Convert.ToBase64String(binary.Bytes),
            BsonTimestamp timestamp => $"Timestamp({(uint)timestamp.Timestamp}, {(uint)timestamp.Increment})",
            _ => value.ToString() ?? "",
        };
    }

    private BsonValue Unbox(JsValue self) => self is BsonBox box ? box.Value : throw _engine.TypeError("Not a BSON value.");
}
