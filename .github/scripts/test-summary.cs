// Summarises a `dotnet test` results directory, test counts and each library's coverage, for the GitHub job summary
// ($GITHUB_STEP_SUMMARY; standard output when that isn't set).
//
//   dotnet run --file .github/scripts/test-summary.cs -- <title> <results directory> [minimum line coverage, in %]
//
// The directory is the one given to `dotnet test --results-directory ... --results-directory-layout per-module`, so
// each test run's TRX and Cobertura files are in <project>/<framework>_<architecture>/. With a minimum, the exit code
// is 1 when a run's line coverage, over every library it measured, is lower.

using System.Globalization;
using System.Text;
using System.Xml.Linq;

if (args.Length is < 2 or > 3)
{
    await Console.Error.WriteLineAsync("Usage: test-summary.cs <title> <results directory> [minimum line coverage %]").ConfigureAwait(false);
    return 2;
}

var title = args[0];
var directory = args[1];
double? minimum = args.Length == 3 ? double.Parse(args[2], CultureInfo.InvariantCulture) : null;

var runs = Directory.Exists(directory)
    ? Directory.GetDirectories(directory)
        .SelectMany(Directory.GetDirectories)
        .Order(StringComparer.Ordinal)
        .Select(Run.Read)
        .Where(r => r.Tests is not null || r.Coverage is not null)
        .ToList()
    : [];

var summary = new StringBuilder();
summary.AppendLine(CultureInfo.InvariantCulture, $"### {title}").AppendLine();
if (runs.Count == 0)
{
    summary.AppendLine("No results were written: the run was stopped before it finished. The test step's log says why.");
    await Write(summary.ToString()).ConfigureAwait(false);
    return 0;
}

var named = runs.Select(r => r.Project).Distinct().Count() > 1
    ? runs.Select(r => (Run: r, Name: $"{r.Project} {r.Framework}")).ToList()
    : runs.Select(r => (Run: r, Name: r.Framework)).ToList();

summary.AppendLine("| Tests | Passed | Failed | Skipped |").AppendLine("| --- | ---: | ---: | ---: |");
foreach (var (run, name) in named)
{
    summary.AppendLine(run.Tests is { } t
        ? string.Create(CultureInfo.InvariantCulture, $"| {name} | {t.Passed} | {t.Failed} | {t.Skipped} |")
        : $"| {name} | no TRX report | | |");
}

var measured = named.Where(n => n.Run.Coverage is not null).ToList();
var failures = new List<string>();
if (measured.Count > 0)
{
    summary.AppendLine().AppendLine("Line coverage (branch coverage) of each library the tests loaded:").AppendLine();
    summary.AppendLine("| Library | " + string.Join(" | ", measured.Select(m => m.Name)) + " |");
    summary.AppendLine("| --- |" + string.Concat(Enumerable.Repeat(" ---: |", measured.Count)));
    foreach (var library in measured.SelectMany(m => m.Run.Coverage!.Libraries.Keys).Distinct().Order(StringComparer.Ordinal))
    {
        summary.AppendLine($"| {library} | " + string.Join(" | ", measured.Select(m =>
            m.Run.Coverage!.Libraries.TryGetValue(library, out var c) ? c.ToString() : "")) + " |");
    }

    summary.AppendLine("| **All** | " + string.Join(" | ", measured.Select(m => $"**{m.Run.Coverage!.All}**")) + " |");

    if (minimum is { } floor)
    {
        summary.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Minimum line coverage: {floor:0.#}%.");
        failures.AddRange(measured
            .Where(m => m.Run.Coverage!.All.Lines * 100 < floor)
            .Select(m => string.Create(CultureInfo.InvariantCulture,
                $"{title}, {m.Name}: line coverage is {m.Run.Coverage!.All.Lines:0.0%}, under the minimum of {floor:0.#}%.")));
    }
}

await Write(summary.ToString()).ConfigureAwait(false);
foreach (var failure in failures)
{
    // A GitHub Actions error annotation.
    Console.WriteLine($"::error title=Coverage::{failure}");
}

return failures.Count == 0 ? 0 : 1;

static async Task Write(string markdown)
{
    var path = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
    if (string.IsNullOrEmpty(path))
    {
        Console.Write(markdown);
    }
    else
    {
        await File.AppendAllTextAsync(path, markdown + Environment.NewLine).ConfigureAwait(false);
    }
}

internal sealed record Rates(double Lines, double Branches)
{
    public static Rates Of(XElement element) => new(Rate(element, "line-rate"), Rate(element, "branch-rate"));

    private static double Rate(XElement element, string name) =>
        double.Parse((string?)element.Attribute(name) ?? "0", CultureInfo.InvariantCulture);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Lines:0.0%} ({Branches:0.0%})");
}

internal sealed record Coverage(Rates All, IReadOnlyDictionary<string, Rates> Libraries);

internal sealed record Tests(int Passed, int Failed, int Skipped);

internal sealed record Run(string Project, string Framework, Tests? Tests, Coverage? Coverage)
{
    /// <summary>A test run's directory, <c>&lt;project&gt;/&lt;framework&gt;_&lt;architecture&gt;</c>.</summary>
    public static Run Read(string directory)
    {
        var project = Path.GetFileName(Path.GetDirectoryName(directory))!;
        var run = Path.GetFileName(directory);
        var framework = run.Contains('_', StringComparison.Ordinal) ? run[..run.LastIndexOf('_')] : run;

        var trx = Directory.GetFiles(directory, "*.trx").Order(StringComparer.Ordinal).FirstOrDefault();
        var cobertura = Directory.GetFiles(directory, "*.cobertura.xml").Order(StringComparer.Ordinal).FirstOrDefault();
        return new Run(project, framework, trx is null ? null : ReadTests(trx), cobertura is null ? null : ReadCoverage(cobertura));
    }

    private static Tests ReadTests(string path)
    {
        var outcomes = XDocument.Load(path).Descendants()
            .Where(e => e.Name.LocalName == "UnitTestResult")
            .Select(e => (string?)e.Attribute("outcome"))
            .ToList();
        var passed = outcomes.Count(o => o == "Passed");
        var skipped = outcomes.Count(o => o == "NotExecuted");
        return new Tests(passed, outcomes.Count - passed - skipped, skipped);
    }

    private static Coverage ReadCoverage(string path)
    {
        var root = XDocument.Load(path).Root!;
        var libraries = root.Descendants("package")
            .GroupBy(p => (string?)p.Attribute("name") ?? "")
            .ToDictionary(g => g.Key, g => Rates.Of(g.First()), StringComparer.Ordinal);
        return new Coverage(Rates.Of(root), libraries);
    }
}
