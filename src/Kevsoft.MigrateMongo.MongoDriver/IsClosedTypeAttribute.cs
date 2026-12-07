#if !NET11_0_OR_GREATER
namespace System.Runtime.CompilerServices;

/// <summary>
/// The marker C# 15 puts on a <c>closed</c> type. .NET 11 has it; the compiler needs it declared to compile <c>closed</c>
/// types for net10.0. Only internal types here are closed, so nothing outside this assembly ever sees it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class IsClosedTypeAttribute : Attribute;
#endif
