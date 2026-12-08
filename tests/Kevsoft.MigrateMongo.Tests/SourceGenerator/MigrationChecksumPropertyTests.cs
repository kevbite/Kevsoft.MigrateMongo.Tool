using CsCheck;
using Kevsoft.MigrateMongo.SourceGenerator;
using Kevsoft.MigrateMongo.Tests.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.SourceGenerator;

/// <summary>
/// Properties of C# migrations' checksums (<see cref="MigrationGenerator.ComputeChecksum"/>) over generated migration
/// classes, laid out by <see cref="ScriptGenerators.Render"/>: laying the same class out differently (whitespace, comments,
/// line endings, including inside verbatim, raw and interpolated multi-line strings) keeps the checksum, changing the code
/// doesn't.
/// </summary>
/// <remarks>
/// A failure is shrunk to the smallest class that still fails and reported with the seed that generated it; set the
/// <c>CsCheck_Seed</c> environment variable to that seed to run the same case again.
/// </remarks>
public sealed class MigrationChecksumPropertyTests
{
    private const int Iterations = 300;

    private static readonly Fragment Header = new("[Migration(\"20260101000001\",~\"probe\")]~public~sealed~class~Probe~:~IMigration~{");
    private static readonly Fragment Footer = new("}");

    // String contents: no quote, backslash, brace (so nothing is an interpolation), line break, ~ or ^. Comment-like text
    // in a string is part of it, not a comment.
    private static readonly Gen<string> Text = Gen.String[Gen.Char["abc XYZ<>:?=()[],;.!|&T/*#"], 0, 8];

    private static readonly Gen<string> Number = Gen.Int[0, 99_999].Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // `^` is replaced with the member's index, so names don't clash; members are on lines of their own where they
    // contain line breaks, as raw strings need.
    private static readonly Gen<string> Member = Gen.OneOf(
        Number.Select(n => $"private~const~int~N^~=~{n};"),
        Text.Select(t => $"private~const~string~S^~=~\"{t}\";"),
        Gen.Select(Text, Text, (a, b) => $"private~const~string~V^~=~@\"{a}\n{b}\";"),
        Gen.Select(Text, Text, (a, b) => $"private~const~string~R^~=~\"\"\"\n        {a}\n        {b}\n        \"\"\";"),
        Text.Select(t => $"private~static~string~I^(int~n)~=>~$$\"\"\"\n        {{{{n}}}}{t}\n        \"\"\";"),
        Number.Select(n => $"private~static~int~F^(int~x)~=>~x~+~{n}~*~2;"),
        Gen.Select(Number, Number, (a, b) => $"private~readonly~int[]~_a^~=~[{a},~{b}];"),
        Number.Select(n => $"public~Task~Down^(MigrationContext~context,~CancellationToken~cancellationToken)~=>~Task.Delay({n},~cancellationToken);"),
        Gen.Const("public~async~Task~UpAsync^(MigrationContext~context,~CancellationToken~cancellationToken)~{~await~Task.Yield();~if~(context~is~null)~{~return;~}~}"));

    private static readonly Gen<Fragment[]> Members = Member.Select(m => new Fragment(m)).Array[0, 6];

    [Fact]
    public void Whitespace_comments_and_line_endings_dont_change_the_checksum()
    {
        Gen.Select(Members, ScriptGenerators.Layouts, ScriptGenerators.Layouts).Sample(
            (members, layout, other) => Checksum(members, other).ShouldBe(Checksum(members, layout)),
            iter: Iterations,
            print: x => Show(x.Item1, x.Item2) + "\nand\n" + Show(x.Item1, x.Item3));
    }

    [Fact]
    public void Changing_a_value_changes_the_checksum()
    {
        Gen.Select(Members, ScriptGenerators.Layouts, Gen.Int[0, 6], Gen.Int[0, 999_999]).Sample(
            (members, layout, at, value) =>
            {
                var original = With(members, at, $"private~const~int~Probe~=~{value};");
                var changed = With(members, at, $"private~const~int~Probe~=~{value + 1};");

                Checksum(changed, layout).ShouldNotBe(Checksum(original, layout));
            },
            iter: Iterations,
            print: x => Show(With(x.Item1, x.Item3, $"private~const~int~Probe~=~{x.Item4};"), x.Item2));
    }

    [Fact]
    public void Adding_a_line_to_a_multi_line_string_changes_the_checksum()
    {
        Gen.Select(Members, ScriptGenerators.Layouts, Gen.Int[0, 6]).Sample(
            (members, layout, at) =>
            {
                var original = With(members, at, "private~const~string~Probe~=~@\"one\ntwo\";");
                var changed = With(members, at, "private~const~string~Probe~=~@\"one\n\ntwo\";");

                Checksum(changed, layout).ShouldNotBe(Checksum(original, layout));
            },
            iter: Iterations,
            print: x => Show(With(x.Item1, x.Item3, "private~const~string~Probe~=~@\"one\ntwo\";"), x.Item2));
    }

    private static Fragment[] With(Fragment[] members, int at, string member)
    {
        var list = members.ToList();
        list.Insert(Math.Min(at, list.Count), new Fragment(member));
        return [.. list];
    }

    private static string Checksum(Fragment[] members, Layout layout)
    {
        var tree = CSharpSyntaxTree.ParseText(Render(members, layout), new CSharpParseOptions(LanguageVersion.Latest));
        // The generator's mistake, not the checksum's, if this fails.
        tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return MigrationGenerator.ComputeChecksum(tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Single());
    }

    private static string Render(Fragment[] members, Layout layout) =>
        ScriptGenerators.Render([Header, .. members, Footer], layout);

    private static string Show(Fragment[] members, Layout layout) => ScriptGenerators.Show(Render(members, layout));
}
