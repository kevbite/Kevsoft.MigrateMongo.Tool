using System.Globalization;
using System.Text;
using CsCheck;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>A piece of a generated program; <see cref="Verbatim"/> text has no gaps or index to fill in (see <see cref="ScriptGenerators.Render"/>).</summary>
internal sealed record Fragment(string Text, bool Verbatim = false);

/// <summary>
/// How a generated program is laid out: what goes in each gap between tokens (spaces, tabs, block comments), between
/// statements (line breaks, line comments) and which line ending it uses. Two layouts of the same fragments are the same
/// code.
/// </summary>
internal sealed record Layout(string[] Gaps, string[] Separators, string LineEnding);

/// <summary>
/// Generators of plausible JavaScript for property tests (statements built from fragments of the kinds migrations use,
/// with TypeScript's contextual keywords such as <c>type</c>, <c>declare</c> and <c>readonly</c> as ordinary names), and
/// the layouts both these and other fragments (C# migration classes) are rendered with.
/// </summary>
/// <remarks>
/// In a fragment, <c>~</c> marks a gap between two tokens, where any whitespace or block comment may go, and <c>^</c> is
/// replaced with the fragment's index, so names it declares don't clash with another fragment's. The literals generated
/// never contain either. The JavaScript avoids what TypeScript reads differently from JavaScript (<c>a &lt; b &gt; (c)</c>
/// is a call with a type argument there), so it is JavaScript and TypeScript alike: it has no <c>&gt;</c> comparisons and no
/// parenthesised arrow function after a <c>?</c>.
/// </remarks>
internal static class ScriptGenerators
{
    /// <summary>Names, many of them TypeScript keywords that JavaScript allows as identifiers.</summary>
    private static readonly Gen<string> Name = Gen.OneOf(
        "a", "total", "orders", "_id", "$x", "type", "as", "declare", "satisfies", "readonly", "keyof", "module", "namespace",
        "abstract", "is", "infer", "asserts", "out", "accessor", "override", "global", "unique", "of", "get", "set", "from", "async");

    private static readonly Gen<string> Number = Gen.Frequency(
        (3, Gen.Int[0, 99999].Select(n => n.ToString(CultureInfo.InvariantCulture))),
        (1, Gen.OneOf("1_000", "0x1F", "1e3", "10n", ".5", "0b101")));

    // No quote, backslash, line break, ~ or ^.
    private static readonly Gen<string> Text = Gen.String[Gen.Char["abc XYZ<>:?=()[]{},;.!|&T"], 0, 8];

    private static readonly Gen<string> String = Gen.Select(Text, Gen.Bool, (text, single) => single ? $"'{text}'" : $"\"{text}\"");

    // Template text: no backquote, backslash, $, ~ or ^.
    private static readonly Gen<string> TemplateText = Gen.String[Gen.Char["abc <>:T=;()?!"], 0, 8];

    // Comment text: no * or / (so no */), line break, ~ or ^.
    private static readonly Gen<string> CommentText = Gen.String[Gen.Char["abc <>:T=;()?!as"], 0, 10];

    private static readonly Gen<string> Regex = Gen.OneOf("/a+b/g", "/[<>]:/", "/x\\/y/i", "/(?<n>\\d+)/u", "/=>/");

    private static readonly Gen<string> Literal = Gen.OneOf(Number, String);

    private static readonly Gen<string> Expression = Gen.OneOf(
        Name,
        Number,
        String,
        Gen.Select(Name, Name, (a, b) => $"{a}.{b}"),
        Gen.Select(Name, Number, (a, n) => $"{a}({n})"),
        Gen.Select(Name, Name, (a, b) => $"{a}?.{b}"),
        Gen.Select(Number, Number, (a, b) => $"{a}~+~{b}"),
        Gen.Select(Name, Number, (a, n) => $"{a}~<~{n}"),
        Gen.Select(Name, String, (a, s) => $"{a}~<=~{s}"),
        Gen.Select(Name, String, (a, s) => $"{a}~??~{s}"),
        Gen.Select(Name, Number, (a, n) => $"{a}~===~{n}"),
        Gen.Select(Number, String, (n, s) => $"[{n},~{s}]"),
        Gen.Select(Name, Number, (a, n) => $"{{~{a}:~{n}~}}"),
        Gen.Select(Number, Number, Number, (a, b, c) => $"{a}~/~{b}~/~{c}"),
        Gen.Select(Regex, String, (r, s) => $"{r}.test({s})"),
        Gen.Select(TemplateText, Name, TemplateText, (a, n, b) => $"`{a}${{{n}}}{b}`"),
        Name.Select(a => $"!{a}"),
        Name.Select(a => $"typeof~{a}"),
        Gen.Select(Name, Number, String, (a, n, s) => $"{a}~?~{n}~:~{s}"),
        Gen.Select(Name, Number, (a, n) => $"({a},~{n})"),
        Gen.Const("new~Map()"));

    private static readonly Gen<string> ClassMember = Gen.OneOf(
        Gen.Select(Name, Literal, (n, v) => $"{n}~=~{v};"),
        Name.Select(n => $"{n};"),
        Gen.Select(Name, Literal, (n, v) => $"static~{n}~=~{v};"),
        Gen.Select(Name, Literal, (n, v) => $"#{n}%~=~{v};"),
        Gen.Select(Name, Expression, (n, e) => $"{n}(q)~{{~return~{e};~}}"),
        Gen.Select(Name, Literal, (n, v) => $"get~{n}()~{{~return~{v};~}}"),
        Gen.Select(Name, Literal, (n, v) => $"static~async~*{n}()~{{~yield~{v};~}}"),
        Gen.Select(Name, Literal, (n, v) => $"static~{{~{n}~=~{v};~}}"));

    // Private names are numbered (%) to keep them apart.
    private static readonly Gen<string> Class = ClassMember.Array[0, 4].Select(members =>
        "class~C^~{~" + string.Join("~", members.Select((m, i) => m.Replace("%", i.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))) + "~}");

    /// <summary>A JavaScript statement (or comment), ending in <c>;</c>, <c>}</c> or a line break.</summary>
    public static readonly Gen<string> Statement = Gen.OneOf(
        Gen.Select(Name, Expression, (n, e) => $"var~{n}~=~{e};"),
        Gen.Select(Name, Expression, (n, e) => $"{n}~=~{e};"),
        Gen.Select(Name, Expression, (n, e) => $"{n}({e});"),
        Gen.Select(Name, Expression, (n, e) => $"function~f^({n},~p^)~{{~return~{e};~}}"),
        Gen.Select(String, Name, Number, Name, String, (c, a, n, b, s) =>
            $"async~function~up^(db)~{{~await~db.collection({c}).updateMany({{~{a}:~{{~$lt:~{n}~}}~}},~{{~$set:~{{~{b}:~{s}~}}~}});~}}"),
        Gen.Select(Expression, Name, Expression, Name, Expression, (c, f, a, n, e) => $"if~({c})~{{~{f}({a});~}}~else~{{~{n}~=~{e};~}}"),
        Gen.Select(Name, Name, Expression, (n, m, e) => $"for~(const~{n}~of~list^)~{{~{m}.push({e});~}}"),
        Class,
        Gen.Select(Name, Name, Expression, (n, p, e) => $"var~{n}~=~({p},~p^)~=>~{e};"),
        Gen.Select(Name, Name, (n, p) => $"var~{n}~=~async~{p}~=>~{{~await~{p};~}};"),
        Gen.Select(Name, Expression, Literal, Literal, (n, c, a, b) => $"var~{n}~=~{c}~?~{a}~:~{b};"),
        Name.Select(l => $"{l}:~for~(;;)~{{~break~{l};~}}"),
        CommentText.Select(c => $"/* {c} */"),
        CommentText.Select(c => $"// {c}\n"),
        Gen.Select(Name, TemplateText, Expression, TemplateText, (n, a, e, b) => $"var~{n}~=~`{a}${{~{e}~}}{b}`;"),
        Gen.Select(Name, TemplateText, TemplateText, (n, a, b) => $"var~{n}~=~`{a}\n{b}`;"),
        Gen.Select(Name, Text, Text, (n, a, b) => $"var~{n}~=~'{a}\\\n{b}';"),
        Gen.Select(Name, Name, Expression, (a, b, e) => $"{a}?.{b}?.({e});"),
        Gen.Select(Name, Name, (n, s) => $"var~{{~{n},~...rest^~}}~=~{s};"),
        Gen.Select(Name, Expression, Name, Literal, Name, Literal, (a, e, m, v, g, w) =>
            $"({{~{a}:~{e},~{m}()~{{~return~{v};~}},~get~{g}()~{{~return~{w};~}}~}});"),
        String.Select(s => $"export~async~function~down^(db)~{{~await~db.dropCollection({s});~}}"),
        String.Select(s => $"throw~new~Error({s});"),
        Gen.Select(Name, Name, Number, (a, b, n) => $"do~{{~{a}++;~}}~while~({b}~<~{n});"),
        Gen.Select(Name, Literal, Name, Literal, (a, v, f, w) => $"switch~({a})~{{~case~{v}:~break;~default:~{f}({w});~}}"),
        Gen.Select(Name, Name, (f, e) => $"try~{{~{f}();~}}~catch~({e})~{{~}}~finally~{{~}}"),
        Gen.Select(Name, Name, Literal, (n, k, v) => $"var~{n}~=~()~=>~({{~{k}:~{v}~}});"));

    private static readonly Gen<string> Gap = Gen.Frequency(
        (6, Gen.Const(" ")),
        (1, Gen.OneOf("  ", "\t", " \t ")),
        (1, CommentText.Select(c => $" /* {c} */ ")));

    private static readonly Gen<string> Separator = Gen.Frequency(
        (4, Gen.Const("\n")),
        (1, Gen.OneOf(" ", "\n\n", "\n  ", "\t\n")),
        (1, CommentText.Select(c => $"\n// {c}\n")));

    private static readonly Gen<string> LineEnding = Gen.OneOf("\n", "\r\n", "\r");

    public static readonly Gen<Layout> Layouts = Gen.Select(Gap.Array[16], Separator.Array[8], LineEnding, (g, s, l) => new Layout(g, s, l));

    /// <summary>A layout like <see cref="Layouts"/>, but always with line feeds.</summary>
    public static readonly Gen<Layout> LineFeedLayouts = Layouts.Select(l => l with { LineEnding = "\n" });

    /// <summary>Plain JavaScript statements, to be laid out with <see cref="Render"/>.</summary>
    public static readonly Gen<Fragment[]> JavaScript = Statement.Select(s => new Fragment(s)).Array[1, 8];

    /// <summary>
    /// The fragments laid out: each gap and separator filled in from the layout in turn, each <c>^</c> replaced with the
    /// fragment's index, and line feeds turned into the layout's line ending.
    /// </summary>
    public static string Render(IReadOnlyList<Fragment> fragments, Layout layout)
    {
        var builder = new StringBuilder();
        var gap = 0;
        for (var i = 0; i < fragments.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(layout.Separators[i % layout.Separators.Length]);
            }

            if (fragments[i].Verbatim)
            {
                builder.Append(fragments[i].Text);
                continue;
            }

            foreach (var c in fragments[i].Text)
            {
                _ = c switch
                {
                    '~' => builder.Append(layout.Gaps[gap++ % layout.Gaps.Length]),
                    '^' => builder.Append(i),
                    _ => builder.Append(c),
                };
            }
        }

        return builder.Replace("\n", layout.LineEnding).ToString();
    }

    /// <summary>Text as a C# string literal, so a failure message shows its line breaks and tabs.</summary>
    public static string Show(string text) =>
        "\"" + text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal) + "\"";
}
