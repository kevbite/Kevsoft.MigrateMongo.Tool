using CsCheck;
using Kevsoft.MigrateMongo.Scripting;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>
/// Properties of <see cref="TypeScriptEraser"/> over generated programs: JavaScript statements from
/// <see cref="ScriptGenerators"/> mixed with the TypeScript of <see cref="TypeScriptEraserNodeTests.Corpus"/> (which Node.js
/// erases exactly as we do), laid out with assorted whitespace, comments and line endings.
/// </summary>
/// <remarks>
/// A failure is shrunk to the smallest program that still fails and reported with the seed that generated it; set the
/// <c>CsCheck_Seed</c> environment variable to that seed to run the same case again.
/// </remarks>
public sealed class TypeScriptEraserPropertyTests
{
    private const int Iterations = 500;

    /// <summary>The corpus entries, each followed by an empty statement on its own line so the next entry can't continue it.</summary>
    private static readonly Fragment[] TypeScriptEntries = TypeScriptEraserNodeTests.Corpus
        .Where(Erases)
        .Select(source => new Fragment(source + "\n;", Verbatim: true))
        .ToArray();

    private static readonly Gen<Fragment[]> TypeScript = Gen.Frequency(
            (1, ScriptGenerators.Statement.Select(s => new Fragment(s))),
            (1, Gen.OneOf(TypeScriptEntries)))
        .Array[1, 8];

    private static readonly Gen<string> TypeScriptPrograms =
        Gen.Select(TypeScript, ScriptGenerators.Layouts, ScriptGenerators.Render);

    [Fact]
    public void Erasing_keeps_the_length_and_every_line_break_where_it_was()
    {
        TypeScriptPrograms.Sample(
            source =>
            {
                var erased = Erase(source);

                erased.Length.ShouldBe(source.Length);
                LineBreaks(erased).ShouldBe(LineBreaks(source));
            },
            iter: Iterations,
            print: ScriptGenerators.Show);
    }

    [Fact]
    public void Erasing_erased_code_changes_nothing()
    {
        TypeScriptPrograms.Sample(
            source =>
            {
                var erased = Erase(source);

                Erase(erased).ShouldBe(erased);
            },
            iter: Iterations,
            print: ScriptGenerators.Show);
    }

    [Fact]
    public void JavaScript_is_left_as_it_is()
    {
        Gen.Select(ScriptGenerators.JavaScript, ScriptGenerators.Layouts, ScriptGenerators.Render).Sample(
            source => Erase(source).ShouldBe(source),
            iter: Iterations,
            print: ScriptGenerators.Show);
    }

    private static string Erase(string source) => TypeScriptEraser.Erase(source, "migration.ts");

    private static bool Erases(string source)
    {
        try
        {
            TypeScriptEraser.Erase(source, "migration.ts");
            return true;
        }
        catch (ScriptException)
        {
            return false;
        }
    }

    private static int[] LineBreaks(string text) =>
        [.. text.Select((c, i) => (c, i)).Where(x => x.c is '\n' or '\r' or '\u2028' or '\u2029').Select(x => x.i)];
}
