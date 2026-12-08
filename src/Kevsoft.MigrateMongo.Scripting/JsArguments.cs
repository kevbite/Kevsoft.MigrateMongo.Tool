using Jint;
using Jint.Native;
using Jint.Native.Object;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>Reads the arguments the runtime passes to native functions.</summary>
internal static class JsArguments
{
    /// <summary>The argument at <paramref name="index"/>, or <c>undefined</c> when there are fewer.</summary>
    public static JsValue Arg(this JsValue[] arguments, int index) => arguments.Length > index ? arguments[index] : JsValue.Undefined;

    /// <summary>
    /// A named argument from the object the runtime passes an operation (<c>{ filter, update, options }</c>), or
    /// <c>undefined</c> when it isn't there.
    /// </summary>
    public static JsValue Named(this JsValue arguments, string name) => arguments is ObjectInstance o ? o.Get(name) : JsValue.Undefined;

    /// <summary>A named argument that's a string, or <see langword="null"/> when it's missing or isn't one.</summary>
    public static string? NamedString(this JsValue arguments, string name) => arguments.Named(name) is { } value && value.IsString() ? value.AsString() : null;
}
