namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Turns TypeScript into JavaScript by blanking out its types, like Node.js's type stripping (TypeScript's
/// <c>erasableSyntaxOnly</c>): annotations, interfaces, type aliases, <c>declare</c>d things, <c>as</c> casts and so on are
/// replaced with spaces, keeping line breaks, so every line and column of the code that's left is where it was and errors
/// point into the <c>.ts</c> file without source maps. TypeScript that generates code (enums, namespaces with values,
/// parameter properties, <c>import x = require()</c>, <c>export =</c> and decorators) is rejected with a suggested fix.
/// </summary>
/// <remarks>
/// A tokenizer and recursive-descent parser over JavaScript statements and expressions and TypeScript's type grammar. It
/// doesn't build a syntax tree; it only records which spans are types. Ambiguities (<c>a &lt; b &gt; (c)</c>, arrow
/// functions with return types in conditionals, ...) are resolved as TypeScript's parser resolves them, by trying one
/// reading and backtracking if it fails. A reading that failed at a position isn't tried there again, so nesting can't
/// make the work grow exponentially, and when nothing parses, the error reported is the one furthest into the file
/// (a syntax error in an arrow function's body, say, rather than where reading the arrow as something else failed).
/// What's accepted follows Node.js's type stripping: where erasing would change what the code means (<c>&lt;T&gt;x</c>
/// casts) or TypeScript itself rejects it (parameter modifiers outside a constructor), it's an error.
/// </remarks>
internal static partial class TypeScriptEraser
{
    /// <summary>Erases the types in <paramref name="source"/>, a TypeScript module read from <paramref name="file"/>.</summary>
    /// <exception cref="ScriptException">The file has a syntax error or TypeScript that can't simply be erased.</exception>
    public static string Erase(string source, string file) => new Eraser(source, file).Run();

    private enum Kind
    {
        Eof,
        Identifier,
        PrivateName,
        String,
        Number,
        Template,
        Regex,
        Punctuator,
    }

    /// <summary>A token. <see cref="TemplateHead"/> means a template part ending in <c>${</c>.</summary>
    private readonly record struct Token(Kind Kind, int Start, int End, bool NewlineBefore, bool TemplateHead = false);

    /// <summary>Blanks <c>[Start, End)</c> (keeping line breaks), or when <see cref="Char"/> isn't a space, puts it at Start.</summary>
    private readonly record struct Edit(int Start, int End, char Char);

    private readonly record struct Snapshot(Token Token, Token Previous, int Edits, int ClosedAt);

    /// <summary>A reading tried speculatively, with the flags that change how it parses.</summary>
    private enum Reading
    {
        Arrow,
        AsyncArrow,
        TypeArguments,
        FunctionType,
    }

    /// <summary>The source doesn't parse here. Caught to backtrack when trying one reading of an ambiguity.</summary>
    private sealed class ParseFailure(int position, string message) : Exception(message)
    {
        public int Position { get; } = position;
    }

    private sealed partial class Eraser(string source, string file)
    {
        private static readonly string[] Punctuators =
        [
            "...", "===", "!==", "**=", "<<=", "&&=", "||=", "??=",
            "=>", "==", "!=", "<=", "**", "++", "--", "<<", "&&", "||", "??", "?.", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=",
        ];

        private static readonly HashSet<string> ReservedWords =
        [
            "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export",
            "extends", "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null", "return", "super",
            "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with",
        ];

        private static readonly HashSet<string> ExpressionKeywords =
        [
            "this", "super", "null", "true", "false", "function", "class", "new", "delete", "typeof", "void", "import",
        ];

        private static readonly HashSet<string> ClassModifiers =
        [
            "static", "public", "private", "protected", "readonly", "override", "abstract", "declare", "accessor", "async",
        ];

        private static readonly HashSet<string> ParameterModifiers = ["public", "private", "protected", "readonly", "override"];

        /// <summary>What can follow <c>declare</c> in a declaration.</summary>
        private static readonly HashSet<string> DeclarationKeywords =
        [
            "var", "let", "const", "function", "class", "enum", "interface", "type", "namespace", "module", "abstract", "global",
        ];

        private static readonly HashSet<string> KeywordTypes =
        [
            "any", "unknown", "number", "bigint", "boolean", "string", "symbol", "object", "never", "undefined", "void", "null",
        ];

        private readonly string _src = source;
        private readonly string _file = file;
        private readonly List<Edit> _edits = [];
        private Token _tok;
        private Token _prev;
        private int _ambient;

        // Readings that failed, by where they started, so they aren't tried there again.
        private readonly HashSet<(int Position, Reading Reading, bool NoIn, bool AllowReturnTypeInArrow)> _failed = [];

        // The failure furthest into the source among the readings that were tried and abandoned.
        private ParseFailure? _furthest;

        // Failures in the body of an arrow function read as far as its =>, by where the arrow function started.
        private readonly Dictionary<int, ParseFailure> _arrowBodyFailures = [];

        // Where the last statement that ends with its own } (a block, function or class declaration, try, switch) ended:
        // nothing after it can continue it, so erasing what follows needs no ;.
        private int _closedAt = -1;

        public string Run()
        {
            try
            {
                _tok = ScanAt(0);
                StatementList(switchCase: false);
                if (_tok.Kind != Kind.Eof)
                {
                    throw Unexpected();
                }
            }
            catch (ParseFailure e)
            {
                var failure = _furthest is { } furthest && furthest.Position > e.Position ? furthest : e;
                throw Error(failure.Position, failure.Message);
            }

            var output = _src.ToCharArray();
            foreach (var edit in _edits)
            {
                if (edit.Char == ' ')
                {
                    for (var i = edit.Start; i < edit.End; i++)
                    {
                        if (!IsLineTerminator(output[i]))
                        {
                            output[i] = ' ';
                        }
                    }
                }
                else
                {
                    output[edit.Start] = edit.Char;
                }
            }

            return new string(output);
        }
    }
}
