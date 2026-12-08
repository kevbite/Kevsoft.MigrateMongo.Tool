using System.Buffers.Binary;
using System.Globalization;
using Jint;
using Jint.Native;
using MongoDB.Bson;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The natives behind the runtime's BSON constructors (<c>ObjectId</c>, <c>Decimal128</c>, <c>Long</c>, <c>UUID</c>,
/// <c>Timestamp</c>). They need no database, so every engine has them.
/// </summary>
internal static class BsonTypeNatives
{
    public static void Register(JsObject natives, ScriptEngine engine, ScriptErrors errors, BsonMarshaller bson)
    {
        errors.Define(natives, "objectId", a => bson.Box(a.Arg(0).IsNull() ? ObjectId.GenerateNewId() : ObjectId.Parse(a[0].AsString())));
        errors.Define(natives, "objectIdFromTime", a => bson.Box(ObjectIdFromTime((long)a.Arg(0).AsNumber())));
        errors.Define(natives, "decimal128", a => bson.Box(new BsonDecimal128(Decimal128.Parse(a.Arg(0).AsString()))));
        errors.Define(natives, "long", a => long.TryParse(a.Arg(0).AsString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? bson.Box(new BsonInt64(value))
            : throw engine.TypeError($"Long('{a[0].AsString()}'): not a 64-bit integer."));
        errors.Define(natives, "uuid", a => bson.Box(new BsonBinaryData(a.Arg(0).IsNull() ? Guid.NewGuid() : Guid.Parse(a[0].AsString()), GuidRepresentation.Standard)));
        errors.Define(natives, "timestamp", a => bson.Box(new BsonTimestamp(((long)(uint)a.Arg(0).AsNumber() << 32) | (uint)a.Arg(1).AsNumber())));
    }

    /// <summary>Like the Node.js driver's <c>ObjectId.createFromTime</c>: the timestamp (big-endian) then eight zero bytes.</summary>
    private static ObjectId ObjectIdFromTime(long seconds)
    {
        var bytes = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, unchecked((uint)seconds));
        return new ObjectId(bytes);
    }
}
