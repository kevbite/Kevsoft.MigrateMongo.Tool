using System.Text.Json;
using Jint.Native;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// What the script API's string options accept, defined once, from the C# enums they become. The runtime gets these
/// through the natives (<c>__mm.api</c>) and checks scripts against them, so the runtime and C# can't disagree; a test
/// compares them with the npm package's typings. A script value is the enum member's name in camelCase
/// (<see cref="ValidationAction.ErrorAndLog"/> is <c>'errorAndLog'</c>).
/// </summary>
internal static class ScriptApi
{
    /// <summary>The choices of the collection definition builders, by the name the runtime's messages give the option.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Choices { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["indexes.prune"] = Names<IndexPrune>(),
        ["indexes.onRebuild"] = Names<IndexRebuild>(),
        ["onRebuild"] = Names<IndexRebuild>(),
        ["searchIndexes.prune"] = Names<SearchIndexPrune>(),
        ["options.onUnchangeable"] = Names<UnchangeableOption>(),
        ["options.onConvertToCapped"] = Names<ConvertToCapped>(),
        ["granularity"] = Names<TimeSeriesGranularity>(),
        ["validator.level"] = Names<ValidationLevel>(),
        ["validator.action"] = Names<ValidationAction>(),
    };

    /// <summary>
    /// The options <c>indexes.add</c> takes: those <see cref="ScriptDefinitions"/> reads, and <c>expireAfter</c> and
    /// <c>onRebuild</c>, which the runtime turns into <c>expireAfterSeconds</c> and the index's own rebuild setting.
    /// </summary>
    public static IReadOnlyList<string> IndexOptions { get; } = [.. ScriptDefinitions.IndexOptionNames, "expireAfter", "onRebuild"];

    /// <summary>A migration's <c>transaction</c> export.</summary>
    public static IReadOnlyList<string> TransactionModes { get; } = Names<TransactionMode>();

    /// <summary>The <c>level</c> of <c>context.results.note</c>.</summary>
    public static IReadOnlyList<string> NoteLevels { get; } = Names<NoteLevel>();

    /// <summary>The enum member a script value names, matched exactly; <see langword="null"/> when it names none.</summary>
    public static TEnum? Parse<TEnum>(string value)
        where TEnum : struct, Enum
    {
        foreach (var member in Enum.GetValues<TEnum>())
        {
            if (Name(member.ToString()) == value)
            {
                return member;
            }
        }

        return null;
    }

    /// <summary>The choices, as <c>'a', 'b' or 'c'</c>, for a message.</summary>
    public static string Describe(IReadOnlyList<string> choices) =>
        choices.Count == 1 ? $"'{choices[0]}'" : $"{string.Join(", ", choices.SkipLast(1).Select(c => $"'{c}'"))} or '{choices[^1]}'";

    /// <summary><c>{ choices, indexOptions }</c>, for the runtime.</summary>
    public static JsObject ToJavaScript(ScriptEngine engine)
    {
        var choices = new JsObject(engine.Jint);
        foreach (var (name, values) in Choices)
        {
            choices.Set(name, Array(values));
        }

        return engine.Object(("choices", choices), ("indexOptions", Array(IndexOptions)));

        JsArray Array(IReadOnlyList<string> values) => new(engine.Jint, values.Select(v => (JsValue)new JsString(v)).ToArray());
    }

    private static string[] Names<TEnum>()
        where TEnum : struct, Enum => [.. Enum.GetNames<TEnum>().Select(Name)];

    private static string Name(string member) => JsonNamingPolicy.CamelCase.ConvertName(member);
}
