// Summarises a `dotnet test` results directory, test counts and each library's coverage, for the GitHub job summary
// ($GITHUB_STEP_SUMMARY; standard output when that isn't set).
//
//   dotnet run --file .github/scripts/test-summary.cs -- <title> <results directory> [minimum line coverage, in %]
//
// The directory is the one given to `dotnet test --results-directory ... --results-directory-layout per-module`, so
// each test run's TRX and Cobertura files are in <project>/<framework>_<architecture>/.
//
// The summary never leaves a run out quietly. The exit code is 1, with an error annotation and a line in the summary
// for each problem, when:
//  - the directory holds no test runs: the test step didn't run, or was stopped before it wrote anything;
//  - a run has no TRX report, so its test counts are missing: it was stopped, or the step lost --report-trx;
//  - a report is there but can't be read: it's empty, cut short, or not a TRX or Cobertura report;
//  - with a minimum, a run has no coverage report, or its line coverage, over every library it measured, is lower.
// Without a minimum, coverage is optional: a run without a coverage report is shown as such and doesn't fail. Bad
// arguments exit 2.

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

const string Usage = "Usage: test-summary.cs <title> <results directory> [minimum line coverage %]";

if (args.Length is < 2 or > 3)
{
    await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
    return 2;
}

var title = args[0];
var directory = args[1];
double? minimum = null;
if (args.Length == 3)
{
    if (!double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) || percent is not (>= 0 and <= 100))
    {
        await Console.Error.WriteLineAsync($"The minimum line coverage, \"{args[2]}\", isn't a percentage from 0 to 100. {Usage}").ConfigureAwait(false);
        return 2;
    }

    minimum = percent;
}

// Every run directory counts, reports or not: the test platform makes it when the run starts, so a run stopped before
// it wrote a report still shows up, as a run with no TRX report.
var runs = Directory.Exists(directory)
    ? Directory.GetDirectories(directory)
        .SelectMany(Directory.GetDirectories)
        .Order(StringComparer.Ordinal)
        .Select(Run.Read)
        .ToList()
    : [];

var named = runs.Select(r => r.Project).Distinct().Count() > 1
    ? runs.Select(r => (Run: r, Name: $"{r.Project} {r.Framework}")).ToList()
    : runs.Select(r => (Run: r, Name: r.Framework)).ToList();

var summary = new StringBuilder();
summary.AppendLine(CultureInfo.InvariantCulture, $"### {title}").AppendLine();

var problems = new List<string>();
if (runs.Count == 0)
{
    problems.Add($"no test results in {directory}: the test step didn't run, or was stopped before it wrote any.");
}
else
{
    summary.AppendLine("| Tests | Passed | Failed | Skipped |").AppendLine("| --- | ---: | ---: | ---: |");
    foreach (var (run, name) in named)
    {
        summary.AppendLine(run.Tests.Value is { } t
            ? string.Create(CultureInfo.InvariantCulture, $"| {name} | {t.Passed} | {t.Failed} | {t.Skipped} |")
            : $"| {name} | {run.Tests.Gap} | | |");
    }

    // Every run gets a column once coverage was measured or asked for, so one without it shows as a gap.
    var measured = named.Where(n => n.Run.Coverage.Value is not null).ToList();
    if (measured.Count > 0 || minimum is not null)
    {
        summary.AppendLine().AppendLine("Line coverage (branch coverage) of each library the tests loaded:").AppendLine();
        summary.AppendLine("| Library | " + string.Join(" | ", named.Select(n => n.Name)) + " |");
        summary.AppendLine("| --- |" + string.Concat(Enumerable.Repeat(" ---: |", named.Count)));
        foreach (var library in measured.SelectMany(m => m.Run.Coverage.Value!.Libraries.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            summary.AppendLine($"| {library} | " + string.Join(" | ", named.Select(n =>
                n.Run.Coverage.Value is { } c && c.Libraries.TryGetValue(library, out var rates) ? rates.ToString() : "")) + " |");
        }

        summary.AppendLine("| **All** | " + string.Join(" | ", named.Select(n =>
            n.Run.Coverage.Value is { } c ? $"**{c.All}**" : n.Run.Coverage.Gap)) + " |");

        if (minimum is { } floor)
        {
            summary.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Minimum line coverage: {floor:0.#}%.");
        }
    }

    foreach (var (run, name) in named)
    {
        if (run.Tests.Value is null)
        {
            problems.Add($"{name}: {run.Tests.Why}, so its test counts are missing.");
        }

        if (run.Coverage.Value is { } coverage)
        {
            if (minimum is { } floor && coverage.All.Lines * 100 < floor)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: line coverage is {coverage.All.Lines:0.0%}, under the minimum of {floor:0.#}%."));
            }
        }
        else if (!run.Coverage.Missing)
        {
            problems.Add($"{name}: {run.Coverage.Why}.");
        }
        else if (minimum is { } floor)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"{name}: {run.Coverage.Why}, so the {floor:0.#}% minimum wasn't checked."));
        }
    }
}

if (problems.Count > 0)
{
    summary.AppendLine().AppendLine("**Problems:**").AppendLine();
    foreach (var problem in problems)
    {
        summary.AppendLine(CultureInfo.InvariantCulture, $"- {problem}");
    }
}

await Write(summary.ToString()).ConfigureAwait(false);
foreach (var problem in problems)
{
    // A GitHub Actions error annotation; a message's %, CR and LF are escaped, or they'd end or change the command.
    var message = $"{title}, {problem}".Replace("%", "%25", StringComparison.Ordinal)
        .Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);
    Console.WriteLine($"::error title=Test summary::{message}");
}

return problems.Count == 0 ? 0 : 1;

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

    // A missing rate, or NaN, would otherwise pass any minimum.
    private static double Rate(XElement element, string name)
    {
        var value = (string?)element.Attribute(name)
            ?? throw new InvalidDataException($"`{element.Name.LocalName}` has no {name}");
        var rate = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return rate is >= 0 and <= 1
            ? rate
            : throw new InvalidDataException($"`{element.Name.LocalName}` has a {name} of {value}, not one from 0 to 1");
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Lines:0.0%} ({Branches:0.0%})");
}

internal sealed record Coverage(Rates All, IReadOnlyDictionary<string, Rates> Libraries);

internal sealed record Tests(int Passed, int Failed, int Skipped);

/// <summary>
/// One of a run's reports: its <see cref="Value"/> when it was read, or else <see cref="File"/>, the report that couldn't
/// be read, and the <see cref="Error"/> that stopped it; neither when there's no report.
/// </summary>
internal sealed record Report<T>(string Kind, string? File, T? Value, string? Error)
    where T : class
{
    public bool Missing => File is null;

    /// <summary>What the summary's tables show for a report that wasn't read.</summary>
    public string Gap => Missing ? $"no {Kind}" : $"unreadable {Kind}";

    /// <summary>Why the report wasn't read.</summary>
    public string Why => Missing ? $"there's no {Kind}" : $"its {Kind}, {File}, can't be read ({Error})";

    public static Report<T> Read(string directory, string pattern, string kind, Func<XElement, T> read)
    {
        var path = Directory.GetFiles(directory, pattern).Order(StringComparer.Ordinal).FirstOrDefault();
        if (path is null)
        {
            return new Report<T>(kind, null, null, null);
        }

        try
        {
            return new Report<T>(kind, Path.GetFileName(path), read(XDocument.Load(path).Root!), null);
        }
        catch (Exception e) when (e is XmlException or InvalidDataException or FormatException or OverflowException or IOException)
        {
            return new Report<T>(kind, Path.GetFileName(path), null, e.Message.TrimEnd('.'));
        }
    }
}

internal sealed record Run(string Project, string Framework, Report<Tests> Tests, Report<Coverage> Coverage)
{
    /// <summary>A test run's directory, <c>&lt;project&gt;/&lt;framework&gt;_&lt;architecture&gt;</c>.</summary>
    public static Run Read(string directory)
    {
        var project = Path.GetFileName(Path.GetDirectoryName(directory))!;
        var run = Path.GetFileName(directory);
        var framework = run.Contains('_', StringComparison.Ordinal) ? run[..run.LastIndexOf('_')] : run;

        return new Run(
            project,
            framework,
            Report<Tests>.Read(directory, "*.trx", "TRX report", ReadTests),
            Report<Coverage>.Read(directory, "*.cobertura.xml", "coverage report", ReadCoverage));
    }

    private static Tests ReadTests(XElement root)
    {
        if (root.Name.LocalName != "TestRun")
        {
            throw new InvalidDataException($"its root element is `{root.Name.LocalName}`, not `TestRun`");
        }

        var outcomes = root.Descendants()
            .Where(e => e.Name.LocalName == "UnitTestResult")
            .Select(e => (string?)e.Attribute("outcome"))
            .ToList();
        var passed = outcomes.Count(o => o == "Passed");
        var skipped = outcomes.Count(o => o == "NotExecuted");
        return new Tests(passed, outcomes.Count - passed - skipped, skipped);
    }

    private static Coverage ReadCoverage(XElement root)
    {
        if (root.Name.LocalName != "coverage")
        {
            throw new InvalidDataException($"its root element is `{root.Name.LocalName}`, not `coverage`");
        }

        var libraries = root.Descendants("package")
            .GroupBy(p => (string?)p.Attribute("name") ?? "")
            .ToDictionary(g => g.Key, g => Rates.Of(g.First()), StringComparer.Ordinal);
        return new Coverage(Rates.Of(root), libraries);
    }
}
