using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Acornima;
using Acornima.Ast;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>Reads script files: checksums and module kinds.</summary>
internal static class ScriptSource
{
    /// <summary>
    /// Reads a script under the root (given relative to it with forward slashes), erasing its types when it's TypeScript
    /// (<see cref="ScriptFiles.IsTypeScript"/>), so what's returned is the JavaScript that runs.
    /// </summary>
    public static string Read(string root, string file) => Prepare(File.ReadAllText(Path.Combine(root, file)), file);

    /// <summary>Erases the types from a script's source when it's TypeScript.</summary>
    public static string Prepare(string source, string file) =>
        ScriptFiles.IsTypeScript(file) ? TypeScriptEraser.Erase(source, file) : source;

    /// <summary>
    /// SHA-256 over the file's tokens joined by single spaces, like C# migrations' checksums, so whitespace and comment
    /// changes don't alter it but any code change does. Automatically inserted semicolons count as <c>;</c> tokens, so a
    /// line break that changes what runs (<c>return</c> then a new line) changes it, while semicolon style doesn't. Neither
    /// does a trailing comma before <c>}</c> or <c>)</c>, nor the file's line endings: a CR LF or a lone CR in a template
    /// literal counts as the LF JavaScript reads it as, so converting a file between LF and CR LF keeps its checksum.
    /// Only this file is covered, not the files it imports.
    /// </summary>
    public static string Checksum(string source, string file)
    {
        var tokens = new List<(int Position, int Order, string Text)>();
        var parser = new Parser(new ParserOptions
        {
            OnToken = (in Token token) =>
            {
                if (token.Kind != TokenKind.EOF)
                {
                    tokens.Add((token.Start, 1, NormaliseLineBreaks(source[token.Start..token.End])));
                }
            },
            // Inserted where the previous token ends, so before whatever comes next.
            OnInsertedSemicolon = (position, _) => tokens.Add((position, 0, ";")),
        });
        Parse(parser, source, file);

        var ordered = tokens.OrderBy(t => t.Position).ThenBy(t => t.Order).Select(t => t.Text).ToList();
        // Trailing commas before } or ) change nothing that runs. Erasing the last specifier of `import { a, type B }`
        // leaves one, so ignoring them keeps the checksum when a migration only adds type imports.
        var significant = ordered.Where((text, i) => !(text == "," && i + 1 < ordered.Count && ordered[i + 1] is "}" or ")"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(" ", significant)));
        var builder = new StringBuilder("sha256:", 7 + (hash.Length * 2));
        foreach (var b in hash)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    // Only template literals and strings with a line continuation (a backslash before a line break) hold a line break, and
    // JavaScript reads either the same whatever the line ending. U+2028 and U+2029 are kept, as templates keep them.
    private static string NormaliseLineBreaks(string text) =>
        text.Contains('\r', StringComparison.Ordinal)
            ? text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : text;

    /// <summary>
    /// Whether a file is CommonJS (<c>module.exports = { up, down }</c>, as migrate-mongo for Node.js writes them) rather
    /// than an ES module: it has no <c>import</c> or <c>export</c> declarations. A file with neither exports nothing as an
    /// ES module, so it's run as CommonJS whatever form its <c>exports</c> assignments take (<c>exports['up'] = ...</c>,
    /// <c>Object.assign(module.exports, ...)</c> and so on).
    /// </summary>
    public static bool IsCommonJs(string source, string file)
    {
        var module = Parse(new Parser(), source, file);
        return !module.Body.Any(s => s is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration);
    }

    /// <summary>
    /// Wraps a CommonJS file as an ES module whose default export is <c>module.exports</c>. The prelude is on the first line
    /// so line numbers in errors still match the file. <c>require</c> only loads <c>@kevsoft/migrate-mongo</c>.
    /// </summary>
    public static string WrapCommonJs(string source) =>
        $"import * as __migrateMongo from '{ScriptModule.Name}'; const module = {{ exports: {{}} }}; let exports = module.exports; " +
        $"const require = specifier => {{ if (specifier === '{ScriptModule.Name}') return __migrateMongo; " +
        $"throw new Error(`require('${{specifier}}') isn't supported: CommonJS migrations can only require('{ScriptModule.Name}'). Use an ES module (import) to share code between scripts.`); }}; " +
        source + "\nexport default module.exports;\n";

    /// <summary>The error for code nested deeper than the parser's stack can take.</summary>
    public const string NestedTooDeeply = "The code is nested too deeply to read. Split the expression or statement up.";

    private static Module Parse(Parser parser, string source, string file)
    {
        try
        {
            return parser.ParseModule(source, file);
        }
        catch (ParseErrorException e)
        {
            throw new ScriptException($"{file}:{e.LineNumber}:{e.Column + 1}: {e.Description}", e);
        }
        catch (InsufficientExecutionStackException e)
        {
            throw new ScriptException($"{file}: {NestedTooDeeply}", e);
        }
    }
}
