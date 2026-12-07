using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tool;

namespace Kevsoft.MigrateMongo.Tests.Tool;

/// <summary>A program the tool ran or started: its file name, arguments and working directory.</summary>
internal sealed record ProcessCall(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    public bool IsDotnet(string command) => FileName == ProcessRunner.DotnetHost && Arguments is [var first, ..] && first == command;
}

/// <summary>
/// The programs the tool's commands run, without running any: <c>dotnet build</c>, <c>msbuild -getProperty</c> and
/// <c>publish</c>, a runner's handshake, and the runner itself, whose side of the protocol a test writes as
/// <see cref="Runner"/>.
/// </summary>
internal sealed class FakeProcesses : IProcessHost
{
    private readonly ConcurrentQueue<ProcessCall> _calls = new();
    private readonly ConcurrentQueue<FakeRunner> _runners = new();

    public static ProcessResult Ok(string standardOutput = "") => new(0, standardOutput, "");

    /// <summary>Everything run or started, in order.</summary>
    public IReadOnlyList<ProcessCall> Calls => [.. _calls];

    /// <summary>The runners started.</summary>
    public IReadOnlyList<FakeRunner> Runners => [.. _runners];

    /// <summary>What <c>dotnet build</c> does.</summary>
    public ProcessResult Build { get; set; } = Ok();

    /// <summary>What <c>dotnet msbuild -getProperty:</c> reports for each property; any other fails.</summary>
    public Dictionary<string, ProcessResult> Properties { get; } = [];

    /// <summary>What <c>dotnet publish</c> does, given its arguments.</summary>
    public Func<IReadOnlyList<string>, ProcessResult> Publish { get; set; } = _ => Ok();

    /// <summary>What a runner answers to <c>--mm-handshake</c>.</summary>
    public ProcessResult Handshake { get; set; } = HandshakeWith([1, 2]);

    /// <summary>A runner's side of the protocol, returning its exit code. By default it reports success.</summary>
    public Func<FakeRunner, Task<int>> Runner { get; set; } = Reports(new CommandResult { ExitCode = ExitCodes.Success });

    public static ProcessResult HandshakeWith(int[] protocol) => Ok(
        "Some build output\n" +
        JsonSerializer.Serialize(
            new HandshakeInfo { Protocol = protocol, Library = "1.2.3", Driver = "3.5.0", Runtime = "10.0.1" },
            ProtocolJsonContext.Default.HandshakeInfo) + "\n");

    /// <summary>A runner that reads the request, writes <paramref name="events"/> and then <paramref name="result"/>.</summary>
    public static Func<FakeRunner, Task<int>> Reports(CommandResult result, params RunnerEvent[] events) => async runner =>
    {
        await runner.ReadLineAsync();
        foreach (var e in events)
        {
            runner.Write(e);
        }

        runner.Write(new RunnerEvent { Type = EventTypes.Result, Result = result });
        return 0;
    };

    public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        _calls.Enqueue(new ProcessCall(fileName, [.. arguments], workingDirectory));
        const string getProperty = "-getProperty:";
        var result = arguments switch
        {
            [.., ProtocolVersions.HandshakeArgument] => Handshake,
            ["build", ..] => Build,
            ["msbuild", .., var property] when property.StartsWith(getProperty, StringComparison.Ordinal) =>
                Properties.GetValueOrDefault(property[getProperty.Length..], new ProcessResult(1, "", "MSB1009: no such property")),
            ["publish", ..] => Publish(arguments),
            _ => throw new InvalidOperationException($"Didn't expect {fileName} {string.Join(' ', arguments)}"),
        };
        return Task.FromResult(result);
    }

    public IRunningProcess Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory, Action<string> standardError)
    {
        _calls.Enqueue(new ProcessCall(fileName, [.. arguments], workingDirectory));
        var runner = new FakeRunner(Runner, standardError);
        _runners.Enqueue(runner);
        return runner;
    }
}

/// <summary>A runner process: the tool writes to its standard input and reads its standard output, both in memory.</summary>
internal sealed class FakeRunner : IRunningProcess
{
    private readonly Channel<string> _input = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly ConcurrentQueue<string> _received = new();
    private readonly Action<string> _standardError;
    private readonly Task<int> _run;

    public FakeRunner(Func<FakeRunner, Task<int>> behaviour, Action<string> standardError)
    {
        _standardError = standardError;
        StandardInput = new LineWriter(_input.Writer);
        StandardOutput = new LineReader(_output.Reader);
        _run = Task.Run(async () =>
        {
            try
            {
                return await behaviour(this);
            }
            finally
            {
                _output.Writer.TryComplete();
            }
        });
    }

    public TextWriter StandardInput { get; }

    public TextReader StandardOutput { get; }

    /// <summary>The lines the runner has read from the tool.</summary>
    public IReadOnlyList<string> Received => [.. _received];

    /// <summary>The request, the first line the tool sent.</summary>
    public RunnerRequest Request => JsonSerializer.Deserialize(Received[0], ProtocolJsonContext.Default.RunnerRequest)!;

    /// <summary>The next line from the tool, or null once it has closed the runner's standard input.</summary>
    public async Task<string?> ReadLineAsync()
    {
        while (await _input.Reader.WaitToReadAsync())
        {
            if (_input.Reader.TryRead(out var line))
            {
                _received.Enqueue(line);
                return line;
            }
        }

        return null;
    }

    public void Write(string line) => _output.Writer.TryWrite(line);

    public void Write(RunnerEvent runnerEvent) => Write(JsonSerializer.Serialize(runnerEvent, ProtocolJsonContext.Default.RunnerEvent));

    public void WriteError(string line) => _standardError(line);

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => _run.WaitAsync(cancellationToken);

    public void Dispose()
    {
        StandardInput.Dispose();
        StandardOutput.Dispose();
    }

    /// <summary>Standard input: each line written is one item, and closing it ends the input.</summary>
    private sealed class LineWriter(ChannelWriter<string> lines) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_line)
            {
                if (value == '\n')
                {
                    lines.TryWrite(_line.ToString().TrimEnd('\r'));
                    _line.Clear();
                }
                else
                {
                    _line.Append(value);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lines.TryComplete();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>Standard output, read a line at a time as the tool does.</summary>
    private sealed class LineReader(ChannelReader<string> lines) : TextReader
    {
        public override string ReadLine() => throw new NotSupportedException("The tool reads the runner's output asynchronously.");

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await lines.WaitToReadAsync(cancellationToken))
            {
                if (lines.TryRead(out var line))
                {
                    return line;
                }
            }

            return null;
        }
    }
}
