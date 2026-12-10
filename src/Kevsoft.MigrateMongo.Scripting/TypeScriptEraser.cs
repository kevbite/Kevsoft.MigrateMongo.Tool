using System.Globalization;
using System.Runtime.CompilerServices;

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
internal static class TypeScriptEraser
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

    private sealed class Eraser(string source, string file)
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

        // ---------------------------------------------------------------- statements

        /// <summary>
        /// Statements up to <c>}</c> or the end. When a whole statement is erased and what follows would otherwise continue
        /// the statement before it (<c>(</c>, <c>[</c>, a template, ...), a <c>;</c> goes where it was. True when every
        /// statement was erased.
        /// </summary>
        private bool StatementList(bool switchCase)
        {
            var allErased = true;
            var unterminated = false;
            while (_tok.Kind != Kind.Eof && !At("}") && !(switchCase && (AtId("case") || AtId("default"))))
            {
                var start = _tok.Start;
                if (Statement())
                {
                    if (unterminated && IsStatementHazard(_tok))
                    {
                        Put(start, ';');
                    }
                }
                else
                {
                    allErased = false;
                    unterminated = !(_prev.Kind == Kind.Punctuator && (Is(_prev, ";") || Is(_prev, "}") && _closedAt == _prev.End));
                }
            }

            return allErased;
        }

        /// <summary>A statement nested in another (<c>if (a) ...</c>): an erased one leaves a <c>;</c>.</summary>
        private void SubStatement()
        {
            var start = _tok.Start;
            if (Statement())
            {
                Put(start, ';');
            }
        }

        /// <summary>Parses a statement, erasing it if it's only types. True when it was erased.</summary>
        private bool Statement()
        {
            EnsureStack();
            var start = _tok.Start;
            var erased = StatementCore();
            if (erased)
            {
                Erase(start, _prev.End);
            }

            return erased;
        }

        private bool StatementCore()
        {
            if (_tok.Kind == Kind.Punctuator)
            {
                if (At("{"))
                {
                    Block();
                    _closedAt = _prev.End;
                    return false;
                }

                if (At(";"))
                {
                    Next();
                    return false;
                }

                if (At("@"))
                {
                    throw Decorator();
                }
            }

            if (_tok.Kind != Kind.Identifier)
            {
                ExpressionStatement();
                return false;
            }

            var peek = Peek();
            switch (Text(_tok))
            {
                case "var":
                    VariableStatement();
                    return false;
                case "const" when IsId(peek, "enum"):
                    Next();
                    return Enum(_prev.Start);
                case "const":
                    VariableStatement();
                    return false;
                case "let" when peek.Kind == Kind.Identifier && !IsReserved(peek) || Is(peek, "[") || Is(peek, "{"):
                    VariableStatement();
                    return false;
                case "function":
                case "async" when IsId(peek, "function") && !peek.NewlineBefore:
                    return FunctionDeclaration();
                case "class":
                    ClassDeclaration();
                    return false;
                case "abstract" when IsId(peek, "class") && !peek.NewlineBefore:
                    EraseToken();
                    ClassDeclaration();
                    return false;
                case "interface" when IsTypeName(peek):
                    Interface();
                    return true;
                case "type" when IsTypeName(peek):
                    TypeAlias();
                    return true;
                case "declare" when IsDeclarationAfterDeclare(peek):
                    Next();
                    _ambient++;
                    try
                    {
                        Statement();
                    }
                    finally
                    {
                        _ambient--;
                    }

                    return true;
                case "namespace" when IsTypeName(peek):
                case "module" when peek.Kind is Kind.String && !peek.NewlineBefore:
                    return Namespace();
                case "module" when IsTypeName(peek):
                    throw Error(_tok.Start,
                        $"'module {Text(peek)}' declares a namespace the old way, which isn't supported. Use 'namespace {Text(peek)}' instead.");
                case "using" when IsUsingBinding(peek, disallowOf: false):
                    VariableStatement();
                    return false;
                case "await" when IsId(peek, "using") && !peek.NewlineBefore && IsUsingBinding(PeekAfter(peek), disallowOf: false):
                    Next();
                    VariableStatement();
                    return false;
                case "global" when _ambient > 0 && Is(peek, "{"):
                    Next();
                    Block();
                    return true;
                case "enum" when peek.Kind == Kind.Identifier:
                    return Enum(_tok.Start);
                case "import" when !Is(peek, "(") && !Is(peek, "."):
                    return Import();
                case "export":
                    return Export();
                case "if":
                    Next();
                    Parenthesized();
                    SubStatement();
                    if (AtId("else"))
                    {
                        Next();
                        SubStatement();
                    }

                    return false;
                case "for":
                    For();
                    return false;
                case "while":
                case "with":
                    Next();
                    Parenthesized();
                    SubStatement();
                    return false;
                case "do":
                    Next();
                    SubStatement();
                    ExpectId("while");
                    Parenthesized();
                    Eat(";");
                    return false;
                case "return":
                case "throw":
                    Next();
                    if (!_tok.NewlineBefore && !At(";") && !At("}") && _tok.Kind != Kind.Eof)
                    {
                        Expression(noIn: false);
                    }

                    Eat(";");
                    return false;
                case "break":
                case "continue":
                    Next();
                    if (_tok.Kind == Kind.Identifier && !_tok.NewlineBefore && !IsReserved(_tok))
                    {
                        Next();
                    }

                    Eat(";");
                    return false;
                case "debugger":
                    Next();
                    Eat(";");
                    return false;
                case "try":
                    Try();
                    _closedAt = _prev.End;
                    return false;
                case "switch":
                    Switch();
                    _closedAt = _prev.End;
                    return false;
            }

            if (!IsReserved(_tok) && Is(peek, ":"))
            {
                ExpectIdentifier();
                Expect(":");
                SubStatement();
                return false;
            }

            ExpressionStatement();
            return false;
        }

        private bool FunctionDeclaration()
        {
            var erased = Function(declaration: true);
            if (!erased)
            {
                _closedAt = _prev.End;
            }

            return erased;
        }

        private void ClassDeclaration()
        {
            Class();
            _closedAt = _prev.End;
        }

        private void ExpressionStatement()
        {
            Expression(noIn: false);
            Eat(";");
        }

        private void Block()
        {
            Expect("{");
            StatementList(switchCase: false);
            Expect("}");
        }

        private void Parenthesized()
        {
            Expect("(");
            Expression(noIn: false);
            Expect(")");
        }

        private void VariableStatement()
        {
            Next();
            VariableDeclarations(noIn: false);
            Eat(";");
        }

        private void VariableDeclarations(bool noIn)
        {
            do
            {
                Binding();
                // `let x!: T`, a definite assignment. On the next line, a ! starts the next statement.
                if (At("!") && !_tok.NewlineBefore)
                {
                    EraseToken();
                }

                TypeAnnotation();
                if (Eat("="))
                {
                    Assignment(noIn);
                }
            }
            while (Eat(","));
        }

        private void For()
        {
            Next();
            if (AtId("await"))
            {
                Next();
            }

            Expect("(");
            if (!At(";"))
            {
                var peek = Peek();
                if (AtId("var") || AtId("const") || AtId("let") && (peek.Kind == Kind.Identifier && !IsId(peek, "in") && !IsId(peek, "of") || Is(peek, "[") || Is(peek, "{"))
                    || AtId("using") && IsUsingBinding(peek, disallowOf: true))
                {
                    Next();
                    VariableDeclarations(noIn: true);
                }
                else if (AtId("await") && IsId(peek, "using") && !peek.NewlineBefore && IsUsingBinding(PeekAfter(peek), disallowOf: false))
                {
                    Next();
                    Next();
                    VariableDeclarations(noIn: true);
                }
                else
                {
                    Expression(noIn: true);
                }
            }

            if (AtId("of"))
            {
                Next();
                Assignment(noIn: false);
            }
            else if (AtId("in"))
            {
                Next();
                Expression(noIn: false);
            }
            else
            {
                Expect(";");
                if (!At(";"))
                {
                    Expression(noIn: false);
                }

                Expect(";");
                if (!At(")"))
                {
                    Expression(noIn: false);
                }
            }

            Expect(")");
            SubStatement();
        }

        private void Try()
        {
            Next();
            Block();
            if (AtId("catch"))
            {
                Next();
                if (Eat("("))
                {
                    Binding();
                    TypeAnnotation();
                    Expect(")");
                }

                Block();
            }

            if (AtId("finally"))
            {
                Next();
                Block();
            }
        }

        private void Switch()
        {
            Next();
            Parenthesized();
            Expect("{");
            while (!At("}"))
            {
                if (AtId("case"))
                {
                    Next();
                    Expression(noIn: false);
                }
                else
                {
                    ExpectId("default");
                }

                Expect(":");
                StatementList(switchCase: true);
            }

            Expect("}");
        }

        /// <summary><c>enum</c> or <c>const enum</c> (at <c>enum</c>): only erasable when declared.</summary>
        private bool Enum(int start)
        {
            if (_ambient == 0)
            {
                throw Error(start,
                    "TypeScript enums aren't supported: they generate code, so they can't be erased. " +
                    "Use an object with 'as const' instead, e.g. const Color = { Red: 'red', Green: 'green' } as const;");
            }

            ExpectId("enum");
            ExpectIdentifier();
            Expect("{");
            while (!At("}"))
            {
                PropertyName();
                if (Eat("="))
                {
                    Assignment(noIn: false);
                }

                if (!Eat(","))
                {
                    break;
                }
            }

            Expect("}");
            return true;
        }

        /// <summary><c>namespace A.B { }</c>, <c>module 'x' { }</c>: erased when it only holds types.</summary>
        private bool Namespace()
        {
            var start = _tok.Start;
            Next();
            if (_tok.Kind == Kind.String)
            {
                Next();
            }
            else
            {
                ExpectIdentifier();
                while (Eat("."))
                {
                    ExpectIdentifier();
                }
            }

            var typesOnly = true;
            if (At("{"))
            {
                Next();
                typesOnly = StatementList(switchCase: false);
                Expect("}");
            }
            else
            {
                Eat(";");
            }

            if (!typesOnly && _ambient == 0)
            {
                throw Error(start,
                    "TypeScript namespaces with values aren't supported: they generate code, so they can't be erased. " +
                    "Use ES modules (export from one file, import in another) instead.");
            }

            return true;
        }

        private void Interface()
        {
            ExpectId("interface");
            ExpectIdentifier();
            TypeParameters();
            if (AtId("extends"))
            {
                Next();
                do
                {
                    Type();
                }
                while (Eat(","));
            }

            ObjectType();
        }

        private void TypeAlias()
        {
            ExpectId("type");
            ExpectIdentifier();
            TypeParameters();
            Expect("=");
            Type();
            Eat(";");
        }

        private bool Import()
        {
            var start = _tok.Start;
            Next();
            if (_tok.Kind == Kind.String)
            {
                Next();
                ImportAttributes();
                Eat(";");
                return false;
            }

            var typeOnly = false;
            if (AtId("type"))
            {
                var peek = Peek();
                if (Is(peek, "{") || Is(peek, "*"))
                {
                    typeOnly = true;
                }
                else if (peek.Kind == Kind.Identifier)
                {
                    // `import type from 'x'` is a default import named type; `import type from from 'x'` imports the type `from`.
                    var after = PeekAfter(peek);
                    typeOnly = !IsId(peek, "from") || IsId(after, "from") || Is(after, "=");
                }

                if (typeOnly)
                {
                    Next();
                }
            }

            if (_tok.Kind == Kind.Identifier)
            {
                Next();
                if (At("="))
                {
                    if (!typeOnly && _ambient == 0)
                    {
                        throw Error(start,
                            "'import x = ...' isn't supported: it generates code, so it can't be erased. " +
                            "Use an ES import instead, e.g. import x from './x.ts'; (or const x = A.B; for an alias).");
                    }

                    Next();
                    if (AtId("require") && Is(Peek(), "("))
                    {
                        ExpectId("require");
                        Expect("(");
                        ExpectString();
                        Expect(")");
                    }
                    else
                    {
                        EntityName();
                    }

                    Eat(";");
                    return true;
                }

                if (!Eat(","))
                {
                    From();
                    return typeOnly;
                }
            }

            if (Eat("*"))
            {
                ExpectId("as");
                ExpectIdentifier();
            }
            else
            {
                Specifiers();
            }

            From();
            return typeOnly;
        }

        private void From()
        {
            ExpectId("from");
            if (_tok.Kind != Kind.String)
            {
                throw Unexpected();
            }

            Next();
            ImportAttributes();
            Eat(";");
        }

        private void ImportAttributes()
        {
            if ((AtId("with") || AtId("assert") && !_tok.NewlineBefore) && Is(Peek(), "{"))
            {
                Next();
                ObjectLiteral();
            }
        }

        /// <summary><c>{ a, type B, c as d }</c>, erasing type-only specifiers and their commas.</summary>
        private void Specifiers()
        {
            Expect("{");
            while (!At("}"))
            {
                var start = _tok.Start;
                var typeOnly = false;
                if (AtId("type"))
                {
                    var peek = Peek();
                    if (IsId(peek, "as"))
                    {
                        // { type as } and { type as as x } are type-only; { type as x } and { type as as } rename `type`.
                        var after = PeekAfter(peek);
                        typeOnly = IsId(after, "as")
                            ? PeekAfter(after).Kind is Kind.Identifier or Kind.String
                            : Is(after, ",") || Is(after, "}");
                    }
                    else
                    {
                        typeOnly = peek.Kind is Kind.Identifier or Kind.String;
                    }

                    if (typeOnly)
                    {
                        Next();
                    }
                }

                ModuleExportName();
                if (AtId("as"))
                {
                    Next();
                    ModuleExportName();
                }

                var end = _prev.End;
                var comma = Eat(",");
                if (typeOnly)
                {
                    Erase(start, comma ? _prev.End : end);
                }

                if (!comma)
                {
                    break;
                }
            }

            Expect("}");
        }

        private void ModuleExportName()
        {
            if (_tok.Kind is not (Kind.Identifier or Kind.String))
            {
                throw Unexpected();
            }

            Next();
        }

        private bool Export()
        {
            var start = _tok.Start;
            Next();
            if (At("="))
            {
                if (_ambient == 0)
                {
                    throw Error(start, "'export =' isn't supported: it generates code, so it can't be erased. Use export default instead.");
                }

                Next();
                Assignment(noIn: false);
                Eat(";");
                return true;
            }

            if (AtId("as") && IsId(Peek(), "namespace"))
            {
                ExpectId("as");
                ExpectId("namespace");
                ExpectIdentifier();
                Eat(";");
                return true;
            }

            if (AtId("import"))
            {
                if (_ambient == 0)
                {
                    throw Error(start,
                        "'export import x = ...' isn't supported: it generates code, so it can't be erased. " +
                        "Use an ES import and export instead.");
                }

                Import();
                return true;
            }

            if (AtId("type") && (Is(Peek(), "{") || Is(Peek(), "*")))
            {
                Next();
                ExportClause();
                return true;
            }

            if (At("*") || At("{"))
            {
                ExportClause();
                return false;
            }

            if (AtId("default"))
            {
                Next();
                var peek = Peek();
                if (AtId("interface") && IsTypeName(peek))
                {
                    Interface();
                    return true;
                }

                if (AtId("abstract") && IsId(peek, "class") && !peek.NewlineBefore)
                {
                    EraseToken();
                    ClassDeclaration();
                    return false;
                }

                if (AtId("function") || AtId("async") && IsId(peek, "function") && !peek.NewlineBefore)
                {
                    return FunctionDeclaration();
                }

                if (AtId("class"))
                {
                    ClassDeclaration();
                    return false;
                }

                Assignment(noIn: false);
                Eat(";");
                return false;
            }

            return Statement();
        }

        /// <summary><c>* from 'x'</c>, <c>* as ns from 'x'</c> or <c>{ a, b as c } [from 'x']</c>.</summary>
        private void ExportClause()
        {
            if (Eat("*"))
            {
                if (AtId("as"))
                {
                    Next();
                    ModuleExportName();
                }

                From();
                return;
            }

            Specifiers();
            if (AtId("from"))
            {
                From();
            }
            else
            {
                Eat(";");
            }
        }

        // ---------------------------------------------------------------- functions and classes

        /// <summary>A function declaration or expression. True for a declaration without a body (an overload).</summary>
        private bool Function(bool declaration)
        {
            if (AtId("async"))
            {
                Next();
            }

            ExpectId("function");
            Eat("*");
            if (_tok.Kind == Kind.Identifier)
            {
                Next();
            }

            TypeParameters();
            RejectParameterProperty(Parameters(), constructor: false);
            ReturnTypeAnnotation();
            if (declaration && !At("{"))
            {
                Eat(";");
                return true;
            }

            FunctionBody();
            return false;
        }

        private void FunctionBody()
        {
            Expect("{");
            StatementList(switchCase: false);
            Expect("}");
        }

        /// <summary>
        /// A parameter list. Returns the first parameter modifier (<c>private x</c> and so on), if there is one: it makes a
        /// parameter property, which only a constructor can have and which generates code, so the caller rejects it once it
        /// knows this is a parameter list (see <see cref="RejectParameterProperty"/>).
        /// </summary>
        private Token? Parameters()
        {
            Expect("(");
            var first = true;
            Token? modifier = null;
            while (!At(")"))
            {
                if (At("@"))
                {
                    throw Decorator();
                }

                var start = _tok.Start;
                if (first && AtId("this") && (Is(Peek(), ":") || Is(Peek(), ",") || Is(Peek(), ")")))
                {
                    Next();
                    if (Eat(":"))
                    {
                        Type();
                    }

                    Erase(start, Eat(",") ? _tok.Start : _prev.End);
                    first = false;
                    continue;
                }

                first = false;
                while (_tok.Kind == Kind.Identifier && ParameterModifiers.Contains(Text(_tok)) && CanFollowModifier(Peek()) && !Peek().NewlineBefore)
                {
                    modifier ??= _tok;
                    Next();
                }

                Eat("...");
                Binding();
                if (At("?"))
                {
                    EraseToken();
                }

                TypeAnnotation();
                if (Eat("="))
                {
                    Assignment(noIn: false);
                }

                if (!Eat(","))
                {
                    break;
                }
            }

            Expect(")");
            return modifier;
        }

        private void RejectParameterProperty(Token? modifier, bool constructor)
        {
            if (modifier is not { } token)
            {
                return;
            }

            throw constructor
                ? Error(token.Start,
                    "TypeScript parameter properties aren't supported: they generate code, so they can't be erased. " +
                    "Declare the field in the class and assign it in the constructor instead (this.x = x;).")
                : Error(token.Start,
                    $"'{Text(token)}' on a parameter makes a parameter property, which TypeScript only allows in a constructor. Remove it.");
        }

        private void Binding()
        {
            EnsureStack();
            if (At("["))
            {
                Next();
                while (!At("]"))
                {
                    if (Eat(","))
                    {
                        continue;
                    }

                    Eat("...");
                    Binding();
                    if (Eat("="))
                    {
                        Assignment(noIn: false);
                    }

                    if (!At("]"))
                    {
                        Expect(",");
                    }
                }

                Next();
            }
            else if (At("{"))
            {
                Next();
                while (!At("}"))
                {
                    if (Eat("..."))
                    {
                        Binding();
                    }
                    else
                    {
                        PropertyName();
                        if (Eat(":"))
                        {
                            Binding();
                        }

                        if (Eat("="))
                        {
                            Assignment(noIn: false);
                        }
                    }

                    if (!Eat(","))
                    {
                        break;
                    }
                }

                Expect("}");
            }
            else if (_tok.Kind == Kind.Identifier && !IsReserved(_tok))
            {
                Next();
            }
            else
            {
                throw Unexpected();
            }
        }

        private void Class()
        {
            // A superclass can be another class expression (`class extends class extends ...`), which nests through
            // LeftHandSide and Primary alone, so it's checked here.
            EnsureStack();
            ExpectId("class");
            if (_tok.Kind == Kind.Identifier && !AtId("extends") && !AtId("implements"))
            {
                Next();
            }

            TypeParameters();
            if (AtId("extends"))
            {
                Next();
                LeftHandSide();
                if (AtTypeArgumentsStart())
                {
                    var start = _tok.Start;
                    TypeArguments();
                    Erase(start, _prev.End);
                }
            }

            if (AtId("implements"))
            {
                var start = _tok.Start;
                Next();
                do
                {
                    Type();
                }
                while (Eat(","));

                Erase(start, _prev.End);
            }

            Expect("{");
            var unterminatedField = false;
            while (!At("}"))
            {
                if (Eat(";"))
                {
                    unterminatedField = false;
                    continue;
                }

                var start = _tok.Start;
                var member = ClassMember();
                if (member.Erased)
                {
                    Erase(start, _prev.End);
                    if (unterminatedField && IsClassMemberHazard(_tok))
                    {
                        Put(start, ';');
                    }

                    continue;
                }

                // `x = 1 \n private [k] = 2` would read as `x = 1[k] = 2` once `private` is gone.
                if (unterminatedField && member.FirstKept is { } firstKept && IsClassMemberHazard(firstKept))
                {
                    Put(start, ';');
                }

                unterminatedField = member.Field && !(_prev.Kind == Kind.Punctuator && Is(_prev, ";"));
            }

            Next();
        }

        /// <summary>A class member. <c>FirstKept</c> is its first token when the modifiers before it were erased.</summary>
        private (bool Erased, bool Field, Token? FirstKept) ClassMember()
        {
            if (At("@"))
            {
                throw Decorator();
            }

            var erased = false;
            var erasedPrefix = false;
            Token? firstKept = null;
            while (_tok.Kind == Kind.Identifier && ClassModifiers.Contains(Text(_tok)))
            {
                var peek = Peek();
                var text = Text(_tok);
                if (text == "static" && Is(peek, "{"))
                {
                    Next();
                    Block();
                    return (false, false, null);
                }

                if (!CanFollowModifier(peek) || peek.NewlineBefore && text != "static")
                {
                    break;
                }

                switch (text)
                {
                    case "declare" or "abstract":
                        erased = true;
                        Next();
                        break;
                    case "public" or "private" or "protected" or "readonly" or "override":
                        erasedPrefix |= firstKept is null;
                        EraseToken();
                        break;
                    default:
                        firstKept ??= _tok;
                        Next();
                        break;
                }
            }

            if ((AtId("get") || AtId("set")) && CanFollowGetOrSet(Peek()))
            {
                firstKept ??= _tok;
                Next();
            }

            firstKept ??= _tok;
            Eat("*");

            if (At("[") && Peek().Kind == Kind.Identifier && Is(PeekAfter(Peek()), ":"))
            {
                IndexSignature();
                Eat(";");
                return (true, false, null);
            }

            var constructor = AtId("constructor") || _tok.Kind == Kind.String && Text(_tok)[1..^1] == "constructor";
            PropertyName();
            if (At("?") || At("!") && !_tok.NewlineBefore)
            {
                EraseToken();
            }

            if (At("(") || At("<"))
            {
                TypeParameters();
                RejectParameterProperty(Parameters(), constructor);
                ReturnTypeAnnotation();
                if (At("{"))
                {
                    FunctionBody();
                    return (erased, false, erasedPrefix ? firstKept : null);
                }

                Eat(";");
                return (true, false, null);
            }

            TypeAnnotation();
            if (Eat("="))
            {
                Assignment(noIn: false);
            }

            Eat(";");
            return (erased, true, erasedPrefix ? firstKept : null);
        }

        private void PropertyName()
        {
            switch (_tok.Kind)
            {
                case Kind.Identifier or Kind.String or Kind.Number or Kind.PrivateName:
                    Next();
                    break;
                case Kind.Punctuator when At("["):
                    Next();
                    Assignment(noIn: false);
                    Expect("]");
                    break;
                default:
                    throw Unexpected();
            }
        }

        // ---------------------------------------------------------------- expressions

        private void Expression(bool noIn)
        {
            Assignment(noIn);
            while (Eat(","))
            {
                Assignment(noIn);
            }
        }

        /// <summary>
        /// An assignment expression. <paramref name="allowReturnTypeInArrow"/> is false in a conditional's true branch, where
        /// <c>a ? (b): c =&gt; d</c> is an arrow function with a return type only when a <c>:</c> follows it (TypeScript's rule).
        /// </summary>
        private void Assignment(bool noIn, bool allowReturnTypeInArrow = true)
        {
            EnsureStack();
            if (AtId("yield"))
            {
                Next();
                if (!_tok.NewlineBefore && At("*"))
                {
                    Next();
                }

                if (!_tok.NewlineBefore && CanStartExpression(_tok))
                {
                    Assignment(noIn, allowReturnTypeInArrow);
                }

                return;
            }

            if (Arrow(noIn, allowReturnTypeInArrow))
            {
                return;
            }

            Conditional(noIn, allowReturnTypeInArrow);
            var length = AssignmentOperatorLength();
            if (length > 0)
            {
                Consume(length);
                Assignment(noIn, allowReturnTypeInArrow);
            }
        }

        private int AssignmentOperatorLength()
        {
            if (_tok.Kind != Kind.Punctuator)
            {
                return 0;
            }

            if (At(">"))
            {
                return Follows(_tok.Start, ">>>=") ? 4 : Follows(_tok.Start, ">>=") ? 3 : 0;
            }

            return At("=") || At("+=") || At("-=") || At("*=") || At("/=") || At("%=") || At("**=") || At("<<=")
                || At("&=") || At("|=") || At("^=") || At("&&=") || At("||=") || At("??=")
                ? _tok.End - _tok.Start
                : 0;
        }

        private bool Arrow(bool noIn, bool allowReturnTypeInArrow)
        {
            if (_tok.Kind == Kind.Identifier)
            {
                var peek = Peek();
                if (AtId("async") && !peek.NewlineBefore)
                {
                    if (peek.Kind == Kind.Identifier && !IsReserved(peek) && IsArrowToken(PeekAfter(peek)))
                    {
                        Next();
                        Next();
                        Next();
                        ArrowBody(noIn, allowReturnTypeInArrow);
                        return true;
                    }

                    if (Is(peek, "(") || Is(peek, "<"))
                    {
                        return Speculate(Reading.AsyncArrow, noIn, allowReturnTypeInArrow, () =>
                        {
                            Next();
                            ParenthesizedArrow(noIn, allowReturnTypeInArrow);
                        });
                    }
                }

                if (!IsReserved(_tok) && IsArrowToken(peek))
                {
                    Next();
                    Next();
                    ArrowBody(noIn, allowReturnTypeInArrow);
                    return true;
                }

                return false;
            }

            return (At("<") || At("(") && MaybeArrowParameters())
                && Speculate(Reading.Arrow, noIn, allowReturnTypeInArrow, () => ParenthesizedArrow(noIn, allowReturnTypeInArrow));
        }

        /// <summary>Cheap check that <c>(</c> may start arrow parameters, to skip trying for most parenthesized expressions.</summary>
        private bool MaybeArrowParameters()
        {
            var peek = Peek();
            if (Is(peek, ")") || Is(peek, "...") || Is(peek, "[") || Is(peek, "{") || Is(peek, "@"))
            {
                return true;
            }

            if (peek.Kind != Kind.Identifier || IsReserved(peek) && !IsId(peek, "this"))
            {
                return false;
            }

            var after = PeekAfter(peek);
            return Is(after, ":") || Is(after, ",") || Is(after, "?") || Is(after, "=") || Is(after, ")")
                || after.Kind == Kind.Identifier && ParameterModifiers.Contains(Text(peek));
        }

        private void ParenthesizedArrow(bool noIn, bool allowReturnTypeInArrow)
        {
            // After these, a line break ends the statement (or makes `async` an identifier), so when one is inside the type
            // parameters, the ( moves up to where the < was, as Node.js does: `return <T,\n U>(x: T) => x`.
            var restricted = !_tok.NewlineBefore && (IsId(_prev, "return") || IsId(_prev, "throw") || IsId(_prev, "yield") || IsId(_prev, "async"));
            var arrowStart = _tok.Start;
            var typeParameters = _tok.Start;
            TypeParameters();
            if (restricted && _tok.Start > typeParameters && At("(") && ContainsLineTerminator(typeParameters, _tok.Start))
            {
                Put(typeParameters, '(');
                Put(_tok.Start, ' ');
            }

            var modifier = Parameters();
            var closeParen = _prev.Start;
            var hasReturnType = At(":");
            if (hasReturnType)
            {
                var start = _tok.Start;
                Next();
                ReturnType();
                var end = _prev.End;
                if (!At("=>") || _tok.NewlineBefore)
                {
                    throw Unexpected();
                }

                Erase(start, end);
                // A line break after `)` or in the return type would separate `)` from `=>`, which JavaScript doesn't allow.
                if (ContainsLineTerminator(closeParen, end))
                {
                    Put(closeParen, ' ');
                    Put(end - 1, ')');
                }
            }

            if (!At("=>") || _tok.NewlineBefore)
            {
                throw Unexpected();
            }

            RejectParameterProperty(modifier, constructor: false);
            Next();
            try
            {
                ArrowBody(noIn, allowReturnTypeInArrow);
            }
            catch (ParseFailure e)
            {
                // Read as far as =>, so this is an arrow function: what's wrong is in its body, even if what came before
                // can be read another way (`<T>(x)` as a cast).
                _arrowBodyFailures.TryAdd(arrowStart, e);
                throw;
            }

            if (hasReturnType && !allowReturnTypeInArrow && !At(":"))
            {
                throw Unexpected();
            }
        }

        private void ArrowBody(bool noIn, bool allowReturnTypeInArrow)
        {
            if (At("{"))
            {
                FunctionBody();
            }
            else
            {
                Assignment(noIn, allowReturnTypeInArrow);
            }
        }

        private void Conditional(bool noIn, bool allowReturnTypeInArrow)
        {
            Binary(0, noIn);
            if (Eat("?"))
            {
                Assignment(noIn: false, allowReturnTypeInArrow: false);
                Expect(":");
                Assignment(noIn, allowReturnTypeInArrow);
            }
        }

        private void Binary(int precedence, bool noIn)
        {
            EnsureStack();
            Unary();
            while (true)
            {
                var (newPrecedence, length) = BinaryOperator(noIn);
                if (newPrecedence <= 0 || (length == 2 && Follows(_tok.Start, "**") ? newPrecedence < precedence : newPrecedence <= precedence))
                {
                    return;
                }

                if (AtId("as") || AtId("satisfies"))
                {
                    if (_tok.NewlineBefore)
                    {
                        return;
                    }

                    var start = _tok.Start;
                    Next();
                    Type();
                    Erase(start, _prev.End);
                    // In TypeScript `x as T` then a line starting with ( [ or ` is a new statement; in JavaScript it'd be a call.
                    if (_tok.NewlineBefore && (At("(") || At("[") || _tok.Kind == Kind.Template))
                    {
                        Put(start, ';');
                    }

                    continue;
                }

                Consume(length);
                Binary(newPrecedence, noIn);
            }
        }

        /// <summary>The precedence (TypeScript's numbering) and length of the binary operator here, or 0.</summary>
        private (int Precedence, int Length) BinaryOperator(bool noIn)
        {
            if (_tok.Kind == Kind.Identifier)
            {
                return Text(_tok) switch
                {
                    "in" when !noIn => (11, 2),
                    "instanceof" => (11, 10),
                    "as" or "satisfies" => (11, _tok.End - _tok.Start),
                    _ => (0, 0),
                };
            }

            if (_tok.Kind != Kind.Punctuator)
            {
                return (0, 0);
            }

            if (At(">"))
            {
                return Follows(_tok.Start, ">>>=") || Follows(_tok.Start, ">>=") ? (0, 0)
                    : Follows(_tok.Start, ">>>") ? (12, 3)
                    : Follows(_tok.Start, ">>") ? (12, 2)
                    : Follows(_tok.Start, ">=") ? (11, 2)
                    : (11, 1);
            }

            var length = _tok.End - _tok.Start;
            return Text(_tok) switch
            {
                "??" => (4, length),
                "||" => (5, length),
                "&&" => (6, length),
                "|" => (7, length),
                "^" => (8, length),
                "&" => (9, length),
                "==" or "!=" or "===" or "!==" => (10, length),
                "<" or "<=" => (11, length),
                "<<" => (12, length),
                "+" or "-" => (13, length),
                "*" or "/" or "%" => (14, length),
                "**" => (15, length),
                _ => (0, 0),
            };
        }

        private void Unary()
        {
            EnsureStack();

            // Prefix operators are read in a loop rather than by recursion: the JIT may turn that recursion into a tail
            // call, so whether a long run of them ran out of stack would depend on how the method was compiled.
            while ((_tok.Kind == Kind.Punctuator && (At("!") || At("~") || At("+") || At("-") || At("++") || At("--")))
                || AtId("delete") || AtId("void") || AtId("typeof") || AtId("await"))
            {
                Next();
            }

            if (At("<"))
            {
                // <T>x, a type assertion (a generic arrow function was tried first). Erasing it can change what the code
                // means (`<T>{ a }` would become a block, `return <T>` then a line break would return nothing), so like
                // Node.js, reject it, once it's read whole: if it doesn't parse, the error that's reported is the one
                // furthest in, such as one in the body of a generic arrow function that didn't parse. A generic arrow
                // function with untyped parameters reads as a cast too (`<T>(x) => ...`), so if one was read from here
                // as far as its =>, the error is the one in its body.
                var start = _tok.Start;
                Next();
                Type();
                Expect(">");
                Unary();
                if (_arrowBodyFailures.TryGetValue(start, out var body))
                {
                    // A reading nested in the body may have failed further in than the one that failed the body (a nested
                    // arrow function's body, abandoned for another reading that failed sooner).
                    var failure = _furthest is { } furthest && furthest.Position > body.Position ? furthest : body;
                    throw Error(failure.Position, failure.Message);
                }

                throw Error(start,
                    "Type assertions with angle brackets (<T>expr) aren't supported: erasing them can change what the code means. " +
                    "Use 'expr as T' instead.");
            }

            LeftHandSide();
            if ((At("++") || At("--")) && !_tok.NewlineBefore)
            {
                Next();
            }
        }

        private void LeftHandSide()
        {
            if (AtId("new"))
            {
                New();
            }
            else
            {
                Primary();
            }

            MemberRest(allowCall: true);
        }

        private void New()
        {
            EnsureStack();
            Next();
            if (Eat("."))
            {
                ExpectId("target");
                return;
            }

            if (AtId("new"))
            {
                New();
            }
            else
            {
                Primary();
            }

            MemberRest(allowCall: false);
            if (At("("))
            {
                Arguments();
            }
        }

        private void MemberRest(bool allowCall)
        {
            while (true)
            {
                if (Eat("."))
                {
                    if (_tok.Kind is not (Kind.Identifier or Kind.PrivateName))
                    {
                        throw Unexpected();
                    }

                    Next();
                }
                else if (At("?.") && allowCall)
                {
                    Next();
                    if (AtTypeArgumentsStart())
                    {
                        var start = _tok.Start;
                        TypeArguments();
                        Erase(start, _prev.End);
                        Arguments();
                    }
                    else if (At("("))
                    {
                        Arguments();
                    }
                    else if (Eat("["))
                    {
                        Expression(noIn: false);
                        Expect("]");
                    }
                    else if (_tok.Kind is Kind.Identifier or Kind.PrivateName)
                    {
                        Next();
                    }
                    else
                    {
                        throw Unexpected();
                    }
                }
                else if (Eat("["))
                {
                    Expression(noIn: false);
                    Expect("]");
                }
                else if (_tok.Kind == Kind.Template)
                {
                    Template(type: false);
                }
                else if (At("!") && !_tok.NewlineBefore)
                {
                    EraseToken();
                }
                else if (AtTypeArgumentsStart() && TypeArgumentsInExpression())
                {
                }
                else if (allowCall && At("("))
                {
                    Arguments();
                }
                else
                {
                    return;
                }
            }
        }

        /// <summary><c>f&lt;T&gt;</c>: type arguments if what follows the <c>&gt;</c> fits (TypeScript's <c>canFollowTypeArguments</c>).</summary>
        private bool TypeArgumentsInExpression() => Speculate(Reading.TypeArguments, false, false, () =>
        {
            var start = _tok.Start;
            TypeArguments();
            var close = _prev.Start;
            if (close + 1 < _src.Length && _src[close + 1] is '>' or '=')
            {
                throw Unexpected();
            }

            var canFollow = At("(") || _tok.Kind == Kind.Template
                || !(At("<") || At(">") || At("+") || At("-"))
                && (_tok.NewlineBefore || BinaryOperator(noIn: false).Precedence > 0 || !CanStartExpression(_tok));
            if (!canFollow)
            {
                throw Unexpected();
            }

            Erase(start, _prev.End);
        });

        private void Arguments()
        {
            Expect("(");
            while (!At(")"))
            {
                Eat("...");
                Assignment(noIn: false);
                if (!Eat(","))
                {
                    break;
                }
            }

            Expect(")");
        }

        private void Primary()
        {
            switch (_tok.Kind)
            {
                case Kind.Identifier:
                    var peek = Peek();
                    switch (Text(_tok))
                    {
                        case "function":
                            Function(declaration: false);
                            return;
                        case "async" when IsId(peek, "function") && !peek.NewlineBefore:
                            Function(declaration: false);
                            return;
                        case "class":
                            Class();
                            return;
                        case "import" when Is(peek, "."):
                            ExpectId("import");
                            Expect(".");
                            ExpectId("meta");
                            return;
                    }

                    if (IsReserved(_tok) && !ExpressionKeywords.Contains(Text(_tok)))
                    {
                        throw Unexpected();
                    }

                    Next();
                    return;
                case Kind.Number or Kind.String or Kind.PrivateName or Kind.Regex:
                    Next();
                    return;
                case Kind.Template:
                    Template(type: false);
                    return;
                case Kind.Punctuator:
                    if (At("("))
                    {
                        Next();
                        Expression(noIn: false);
                        Expect(")");
                        return;
                    }

                    if (At("["))
                    {
                        ArrayLiteral();
                        return;
                    }

                    if (At("{"))
                    {
                        ObjectLiteral();
                        return;
                    }

                    if (At("/") || At("/="))
                    {
                        _tok = ScanRegex(_tok);
                        Next();
                        return;
                    }

                    if (At("@"))
                    {
                        throw Decorator();
                    }

                    break;
            }

            throw Unexpected();
        }

        private void ArrayLiteral()
        {
            Expect("[");
            while (!At("]"))
            {
                if (Eat(","))
                {
                    continue;
                }

                Eat("...");
                Assignment(noIn: false);
                if (!At("]"))
                {
                    Expect(",");
                }
            }

            Next();
        }

        private void ObjectLiteral()
        {
            Expect("{");
            while (!At("}"))
            {
                if (Eat("..."))
                {
                    Assignment(noIn: false);
                }
                else
                {
                    if (AtId("async") && CanFollowModifier(Peek()) && !Peek().NewlineBefore)
                    {
                        Next();
                    }

                    if ((AtId("get") || AtId("set")) && CanFollowGetOrSet(Peek()))
                    {
                        Next();
                    }

                    Eat("*");
                    PropertyName();
                    if (At("(") || At("<"))
                    {
                        TypeParameters();
                        RejectParameterProperty(Parameters(), constructor: false);
                        ReturnTypeAnnotation();
                        FunctionBody();
                    }
                    else if (Eat(":") || Eat("="))
                    {
                        Assignment(noIn: false);
                    }
                }

                if (!Eat(","))
                {
                    break;
                }
            }

            Expect("}");
        }

        /// <summary>A template literal (or literal type) at its first part, parsing what's in each <c>${ }</c>.</summary>
        private void Template(bool type)
        {
            while (_tok.TemplateHead)
            {
                Next();
                if (type)
                {
                    Type();
                }
                else
                {
                    Expression(noIn: false);
                }

                if (!At("}"))
                {
                    throw Unexpected();
                }

                _tok = ScanTemplate(_tok.Start, _tok.Start + 1, _tok.NewlineBefore);
            }

            Next();
        }

        // ---------------------------------------------------------------- types

        /// <summary><c>: T</c>, erased, if there is one.</summary>
        private void TypeAnnotation()
        {
            if (At(":"))
            {
                var start = _tok.Start;
                Next();
                Type();
                Erase(start, _prev.End);
            }
        }

        private void ReturnTypeAnnotation()
        {
            if (At(":"))
            {
                var start = _tok.Start;
                Next();
                ReturnType();
                Erase(start, _prev.End);
            }
        }

        /// <summary>A type, or a type predicate (<c>x is T</c>, <c>asserts x [is T]</c>).</summary>
        private void ReturnType()
        {
            var peek = Peek();
            if (AtId("asserts") && peek.Kind == Kind.Identifier && !peek.NewlineBefore && !IsId(peek, "is"))
            {
                Next();
                Next();
                if (AtId("is") && !_tok.NewlineBefore)
                {
                    Next();
                    Type();
                }

                return;
            }

            if (_tok.Kind == Kind.Identifier && IsId(peek, "is") && !peek.NewlineBefore)
            {
                Next();
                Next();
                Type();
                return;
            }

            Type();
        }

        /// <summary><c>&lt;T extends U = V, ...&gt;</c>, erased, if there are any.</summary>
        private void TypeParameters()
        {
            if (!At("<"))
            {
                return;
            }

            var start = _tok.Start;
            Next();
            while (!At(">"))
            {
                while ((AtId("const") || AtId("in") || AtId("out")) && Peek().Kind == Kind.Identifier)
                {
                    Next();
                }

                if (_tok.Kind != Kind.Identifier)
                {
                    throw Unexpected();
                }

                Next();
                if (AtId("extends"))
                {
                    Next();
                    Type();
                }

                if (Eat("="))
                {
                    Type();
                }

                if (!Eat(","))
                {
                    break;
                }
            }

            Expect(">");
            Erase(start, _prev.End);
        }

        private void TypeArguments()
        {
            // `f<<T>(x: T) => T>(g)` scans as `<<`: its first < opens the type arguments.
            if (At("<<"))
            {
                Consume(1);
            }
            else
            {
                Expect("<");
            }

            do
            {
                if (At(">"))
                {
                    break;
                }

                Type();
            }
            while (Eat(","));

            Expect(">");
        }

        private void Type(bool noConditional = false)
        {
            EnsureStack();
            if (At("<"))
            {
                TypeParameters();
                var modifier = Parameters();
                Expect("=>");
                RejectParameterProperty(modifier, constructor: false);
                ReturnType();
                return;
            }

            if (AtId("new") || AtId("abstract") && IsId(Peek(), "new"))
            {
                if (AtId("abstract"))
                {
                    Next();
                }

                Next();
                TypeParameters();
                var modifier = Parameters();
                Expect("=>");
                RejectParameterProperty(modifier, constructor: false);
                ReturnType();
                return;
            }

            if (At("(") && Speculate(Reading.FunctionType, false, false, () =>
                {
                    var modifier = Parameters();
                    Expect("=>");
                    RejectParameterProperty(modifier, constructor: false);
                    ReturnType();
                }))
            {
                return;
            }

            UnionType(noConditional);
            if (!noConditional && AtId("extends") && !_tok.NewlineBefore)
            {
                Next();
                Type(noConditional: true);
                Expect("?");
                Type();
                Expect(":");
                Type();
            }
        }

        private void UnionType(bool noConditional)
        {
            Eat("|");
            IntersectionType(noConditional);
            while (Eat("|"))
            {
                IntersectionType(noConditional);
            }
        }

        private void IntersectionType(bool noConditional)
        {
            Eat("&");
            TypeOperator(noConditional);
            while (Eat("&"))
            {
                TypeOperator(noConditional);
            }
        }

        private void TypeOperator(bool noConditional)
        {
            EnsureStack();

            // A loop for the same reason as Unary's prefix operators.
            while ((AtId("keyof") || AtId("unique") || AtId("readonly")) && CanStartType(Peek()))
            {
                Next();
            }

            var peek = Peek();
            if (AtId("infer") && peek.Kind == Kind.Identifier)
            {
                ExpectId("infer");
                ExpectIdentifier();
                if (AtId("extends") && !_tok.NewlineBefore)
                {
                    // `infer U extends C` has a constraint unless that makes a conditional type: `infer U extends C ? X : Y`.
                    var snapshot = Save();
                    Next();
                    Type(noConditional: true);
                    if (!noConditional && At("?"))
                    {
                        Restore(snapshot);
                    }
                }

                return;
            }

            PostfixType();
        }

        private void PostfixType()
        {
            PrimaryType();
            while (At("[") && !_tok.NewlineBefore)
            {
                Next();
                if (!At("]"))
                {
                    Type();
                }

                Expect("]");
            }
        }

        private void PrimaryType()
        {
            switch (_tok.Kind)
            {
                case Kind.Identifier:
                    if (AtId("typeof"))
                    {
                        Next();
                        if (AtId("import"))
                        {
                            ImportType();
                        }
                        else
                        {
                            EntityName();
                        }

                        TypeArgumentsOnSameLine();
                        return;
                    }

                    if (AtId("import"))
                    {
                        ImportType();
                        return;
                    }

                    // Keyword types take no type arguments, so `x as number < 10` is a comparison.
                    if (KeywordTypes.Contains(Text(_tok)) && !Is(Peek(), "."))
                    {
                        Next();
                        return;
                    }

                    EntityName();
                    TypeArgumentsOnSameLine();
                    return;
                case Kind.String or Kind.Number:
                    Next();
                    return;
                case Kind.Template:
                    Template(type: true);
                    return;
                case Kind.Punctuator:
                    if (Eat("-"))
                    {
                        if (_tok.Kind != Kind.Number)
                        {
                            throw Unexpected();
                        }

                        Next();
                        return;
                    }

                    if (At("{"))
                    {
                        if (IsMappedType())
                        {
                            MappedType();
                        }
                        else
                        {
                            ObjectType();
                        }

                        return;
                    }

                    if (At("["))
                    {
                        TupleType();
                        return;
                    }

                    if (Eat("("))
                    {
                        Type();
                        Expect(")");
                        return;
                    }

                    break;
            }

            throw Unexpected();
        }

        private void TypeArgumentsOnSameLine()
        {
            if (AtTypeArgumentsStart() && !_tok.NewlineBefore)
            {
                TypeArguments();
            }
        }

        /// <summary><c>A.B.C</c> (or <c>this.x</c>).</summary>
        private void EntityName()
        {
            if (_tok.Kind != Kind.Identifier)
            {
                throw Unexpected();
            }

            Next();
            while (At(".") && Peek().Kind is Kind.Identifier or Kind.PrivateName)
            {
                Next();
                Next();
            }
        }

        /// <summary><c>import('x').A.B&lt;T&gt;</c>.</summary>
        private void ImportType()
        {
            Next();
            Expect("(");
            if (_tok.Kind != Kind.String)
            {
                throw Unexpected();
            }

            Next();
            if (Eat(",") && At("{"))
            {
                ObjectLiteral();
                Eat(",");
            }

            Expect(")");
            while (At(".") && Peek().Kind == Kind.Identifier)
            {
                Next();
                Next();
            }

            TypeArgumentsOnSameLine();
        }

        private void TupleType()
        {
            Expect("[");
            while (!At("]"))
            {
                Eat("...");
                var peek = Peek();
                if (_tok.Kind == Kind.Identifier && (Is(peek, ":") || Is(peek, "?") && Is(PeekAfter(peek), ":")))
                {
                    Next();
                    Eat("?");
                    Next();
                }

                Type();
                Eat("?");
                if (!Eat(","))
                {
                    break;
                }
            }

            Expect("]");
        }

        private bool IsMappedType()
        {
            var peek = Peek();
            if (Is(peek, "+") || Is(peek, "-"))
            {
                return IsId(PeekAfter(peek), "readonly");
            }

            if (IsId(peek, "readonly"))
            {
                peek = PeekAfter(peek);
            }

            if (!Is(peek, "["))
            {
                return false;
            }

            var name = PeekAfter(peek);
            return name.Kind == Kind.Identifier && IsId(PeekAfter(name), "in");
        }

        private void MappedType()
        {
            Expect("{");
            if (At("+") || At("-"))
            {
                Next();
            }

            if (AtId("readonly"))
            {
                Next();
            }

            Expect("[");
            ExpectIdentifier();
            ExpectId("in");
            Type();
            if (AtId("as"))
            {
                Next();
                Type();
            }

            Expect("]");
            if (At("+") || At("-"))
            {
                Next();
                Expect("?");
            }
            else
            {
                Eat("?");
            }

            if (Eat(":"))
            {
                Type();
            }

            if (!Eat(";"))
            {
                Eat(",");
            }

            Expect("}");
        }

        /// <summary><c>{ a: T; b?(): U; [k: string]: V; new (): W; (): X }</c>, an object type or interface body.</summary>
        private void ObjectType()
        {
            Expect("{");
            while (!At("}"))
            {
                TypeMember();
                if (!Eat(";") && !Eat(",") && !At("}") && !_tok.NewlineBefore)
                {
                    throw Unexpected();
                }
            }

            Next();
        }

        private void TypeMember()
        {
            if (At("(") || At("<") || AtId("new") && (Is(Peek(), "(") || Is(Peek(), "<")))
            {
                if (AtId("new"))
                {
                    Next();
                }

                Signature();
                return;
            }

            while (_tok.Kind == Kind.Identifier && (AtId("readonly") || ParameterModifiers.Contains(Text(_tok))) && CanFollowModifier(Peek()) && !Peek().NewlineBefore)
            {
                Next();
            }

            if ((AtId("get") || AtId("set")) && CanFollowGetOrSet(Peek()))
            {
                Next();
            }

            if (At("[") && Peek().Kind == Kind.Identifier && Is(PeekAfter(Peek()), ":"))
            {
                IndexSignature();
                return;
            }

            PropertyName();
            Eat("?");
            if (At("(") || At("<"))
            {
                Signature();
            }
            else if (Eat(":"))
            {
                Type();
            }
        }

        /// <summary><c>[key: K]: V</c>, in a class or an object type.</summary>
        private void IndexSignature()
        {
            Expect("[");
            ExpectIdentifier();
            Expect(":");
            Type();
            Expect("]");
            if (Eat(":"))
            {
                Type();
            }
        }

        private void Signature()
        {
            TypeParameters();
            RejectParameterProperty(Parameters(), constructor: false);
            if (Eat(":"))
            {
                ReturnType();
            }
        }

        // ---------------------------------------------------------------- token predicates

        /// <summary>Whether a modifier (<c>static</c>, <c>private</c>, ...) is one rather than a member's name.</summary>
        private bool CanFollowModifier(Token token) =>
            token.Kind is Kind.Identifier or Kind.String or Kind.Number or Kind.PrivateName
            || Is(token, "[") || Is(token, "{") || Is(token, "*") || Is(token, "...");

        private bool CanFollowGetOrSet(Token token) =>
            token.Kind is Kind.Identifier or Kind.String or Kind.Number or Kind.PrivateName || Is(token, "[");

        private bool CanStartType(Token token) =>
            token.Kind is Kind.Identifier or Kind.String or Kind.Number or Kind.Template
            || Is(token, "(") || Is(token, "[") || Is(token, "{") || Is(token, "-") || Is(token, "<");

        /// <summary>
        /// Whether a statement starting with this token would continue the one before it were there no statement (now
        /// erased) between them.
        /// </summary>
        private bool IsStatementHazard(Token token) =>
            token.Kind == Kind.Template
            || Is(token, "(") || Is(token, "[") || Is(token, "+") || Is(token, "-") || Is(token, "/") || Is(token, "/=") || Is(token, "<");

        private bool IsClassMemberHazard(Token token) =>
            IsStatementHazard(token) || Is(token, "*") || IsId(token, "in") || IsId(token, "instanceof");

        private bool IsArrowToken(Token token) => Is(token, "=>") && !token.NewlineBefore;

        /// <summary>TypeScript's <c>isStartOfExpression</c>.</summary>
        private bool CanStartExpression(Token token) => token.Kind switch
        {
            Kind.Eof => false,
            Kind.Identifier => !IsReserved(token) || ExpressionKeywords.Contains(Text(token)),
            Kind.Punctuator => Is(token, "(") || Is(token, "[") || Is(token, "{") || Is(token, "/") || Is(token, "/=")
                || Is(token, "+") || Is(token, "-") || Is(token, "~") || Is(token, "!") || Is(token, "++") || Is(token, "--")
                || Is(token, "<") || Is(token, "@"),
            _ => true,
        };

        private bool IsTypeName(Token token) => token.Kind == Kind.Identifier && !token.NewlineBefore && !IsReserved(token);

        /// <summary>
        /// Whether <c>declare</c> followed by this token starts a declaration (TypeScript's <c>isDeclaration</c>), rather than
        /// being an identifier: <c>declare in x</c>, <c>declare.x</c>.
        /// </summary>
        private bool IsDeclarationAfterDeclare(Token token) =>
            !token.NewlineBefore && token.Kind == Kind.Identifier && DeclarationKeywords.Contains(Text(token));

        /// <summary>
        /// Whether <c>using</c> followed by this token starts a <c>using</c> declaration: a binding name on the same line
        /// (TypeScript's <c>isUsingDeclaration</c>). <c>using[0]</c> and <c>using in x</c> use an identifier named using.
        /// </summary>
        private bool IsUsingBinding(Token token, bool disallowOf) =>
            !token.NewlineBefore && token.Kind == Kind.Identifier && !IsReserved(token) && !(disallowOf && IsId(token, "of"));

        /// <summary>At <c>&lt;</c>, or <c>&lt;&lt;</c> whose first character opens type arguments (<c>f&lt;&lt;T&gt;() =&gt; T&gt;()</c>).</summary>
        private bool AtTypeArgumentsStart() => At("<") || At("<<");

        private bool IsReserved(Token token) => token.Kind == Kind.Identifier && ReservedWords.Contains(Text(token));

        // ---------------------------------------------------------------- parser plumbing

        private string Text(Token token) => _src[token.Start..token.End];

        private bool Is(Token token, string punctuator) =>
            token.Kind == Kind.Punctuator && token.End - token.Start == punctuator.Length && string.CompareOrdinal(_src, token.Start, punctuator, 0, punctuator.Length) == 0;

        private bool IsId(Token token, string word) =>
            token.Kind == Kind.Identifier && token.End - token.Start == word.Length && string.CompareOrdinal(_src, token.Start, word, 0, word.Length) == 0;

        private bool At(string punctuator) => Is(_tok, punctuator);

        private bool AtId(string word) => IsId(_tok, word);

        private bool Follows(int position, string text) => string.CompareOrdinal(_src, position, text, 0, text.Length) == 0;

        private void Next()
        {
            _prev = _tok;
            _tok = ScanAt(_tok.End);
        }

        /// <summary>Consumes the first <paramref name="length"/> characters of the source here, e.g. <c>&gt;&gt;=</c> from <c>&gt;</c> tokens.</summary>
        private void Consume(int length)
        {
            _prev = _tok with { End = _tok.Start + length };
            _tok = ScanAt(_prev.End);
        }

        private bool Eat(string punctuator)
        {
            if (!At(punctuator))
            {
                return false;
            }

            Next();
            return true;
        }

        private void Expect(string punctuator)
        {
            if (!Eat(punctuator))
            {
                throw Unexpected();
            }
        }

        private void ExpectId(string word)
        {
            if (!AtId(word))
            {
                throw Unexpected();
            }

            Next();
        }

        /// <summary>A name: an identifier that isn't a reserved word.</summary>
        private void ExpectIdentifier()
        {
            if (_tok.Kind != Kind.Identifier || IsReserved(_tok))
            {
                throw Unexpected();
            }

            Next();
        }

        private void ExpectString()
        {
            if (_tok.Kind != Kind.String)
            {
                throw Unexpected();
            }

            Next();
        }

        private Token Peek() => ScanAt(_tok.End);

        private Token PeekAfter(Token token) => token.Kind == Kind.Eof ? token : ScanAt(token.End);

        private Snapshot Save() => new(_tok, _prev, _edits.Count, _closedAt);

        private void Restore(Snapshot snapshot)
        {
            _tok = snapshot.Token;
            _prev = snapshot.Previous;
            _closedAt = snapshot.ClosedAt;
            _edits.RemoveRange(snapshot.Edits, _edits.Count - snapshot.Edits);
        }

        /// <summary>
        /// Tries <paramref name="parse"/> (a <paramref name="reading"/> of what's here, parsed with these flags), backtracking
        /// and returning false if it doesn't parse. A reading that failed here once isn't tried here again: it would fail the
        /// same way, and retrying it at every level of nesting (each <c>(</c> in <c>(a = (a = (a = ...)))</c> could start
        /// an arrow function's parameters) made the work double with each level.
        /// </summary>
        private bool Speculate(Reading reading, bool noIn, bool allowReturnTypeInArrow, Action parse)
        {
            var key = (_tok.Start, reading, noIn, allowReturnTypeInArrow);
            if (_failed.Contains(key))
            {
                return false;
            }

            var snapshot = Save();
            try
            {
                parse();
                return true;
            }
            catch (ParseFailure e)
            {
                if (_furthest is null || e.Position > _furthest.Position)
                {
                    _furthest = e;
                }

                Restore(snapshot);
                _failed.Add(key);
                return false;
            }
        }

        /// <summary>
        /// Called on the way into each production that can nest: code nested deeper than the stack can take is an error
        /// rather than a stack overflow, which would end the process.
        /// </summary>
        private void EnsureStack()
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw Error(_tok.Start, ScriptSource.NestedTooDeeply);
            }
        }

        private void Erase(int start, int end)
        {
            if (end > start)
            {
                _edits.Add(new Edit(start, end, ' '));
            }
        }

        private void EraseToken()
        {
            Erase(_tok.Start, _tok.End);
            Next();
        }

        private void Put(int position, char c) => _edits.Add(new Edit(position, position + 1, c));

        private bool ContainsLineTerminator(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                if (IsLineTerminator(_src[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private ParseFailure Unexpected() => new(_tok.Start,
            _tok.Kind == Kind.Eof ? "Unexpected end of input" : $"Unexpected token '{_src[_tok.Start..Math.Min(_tok.End, _tok.Start + 40)]}'");

        private ScriptException Decorator() =>
            _ambient > 0 ? throw Unexpected() : Error(_tok.Start, "Decorators aren't supported.");

        /// <summary>An error at a position, as <c>file:line:column: message</c> like syntax errors in JavaScript files.</summary>
        private ScriptException Error(int position, string message)
        {
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < position && i < _src.Length; i++)
            {
                var c = _src[i];
                if (c == '\r' && i + 1 < _src.Length && _src[i + 1] == '\n')
                {
                    continue;
                }

                if (IsLineTerminator(c))
                {
                    line++;
                    lineStart = i + 1;
                }
            }

            return new ScriptException(string.Create(CultureInfo.InvariantCulture, $"{_file}:{line}:{position - lineStart + 1}: {message}"));
        }

        // ---------------------------------------------------------------- scanner

        private static bool IsLineTerminator(char c) => c is '\n' or '\r' or '\u2028' or '\u2029';

        private static bool IsIdentifierStart(char c) =>
            c is '$' or '_' or '\\' || char.IsAsciiLetter(c)
            || c > 127 && (char.IsLetter(c) || char.IsSurrogate(c) || char.GetUnicodeCategory(c) == UnicodeCategory.LetterNumber);

        private static bool IsIdentifierPart(char c) =>
            IsIdentifierStart(c) || char.IsAsciiDigit(c)
            || c > 127 && (c is '\u200c' or '\u200d' || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation);

        /// <summary>The token starting at or after <paramref name="position"/>, reading <c>/</c> as division and <c>&gt;</c> alone.</summary>
        private Token ScanAt(int position)
        {
            var s = _src;
            var pos = position;
            var newline = false;
            while (pos < s.Length)
            {
                var c = s[pos];
                if (IsLineTerminator(c))
                {
                    newline = true;
                    pos++;
                }
                else if (c is ' ' or '\t' or '\v' or '\f' or '\u00a0' or '\ufeff' || c > 127 && char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator)
                {
                    pos++;
                }
                else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/' || c == '#' && pos == 0 && s.Length > 1 && s[1] == '!')
                {
                    while (pos < s.Length && !IsLineTerminator(s[pos]))
                    {
                        pos++;
                    }
                }
                else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '*')
                {
                    var end = s.IndexOf("*/", pos + 2, StringComparison.Ordinal);
                    end = end < 0 ? s.Length : end + 2;
                    newline |= ContainsLineTerminator(pos, end);
                    pos = end;
                }
                else
                {
                    break;
                }
            }

            if (pos >= s.Length)
            {
                return new Token(Kind.Eof, s.Length, s.Length, newline);
            }

            var start = pos;
            var first = s[pos];
            if (IsIdentifierStart(first) || first == '#' && pos + 1 < s.Length && IsIdentifierStart(s[pos + 1]))
            {
                pos = ScanIdentifier(first == '#' ? pos + 1 : pos);
                return new Token(first == '#' ? Kind.PrivateName : Kind.Identifier, start, pos, newline);
            }

            if (char.IsAsciiDigit(first) || first == '.' && pos + 1 < s.Length && char.IsAsciiDigit(s[pos + 1]))
            {
                return new Token(Kind.Number, start, ScanNumber(pos), newline);
            }

            if (first is '"' or '\'')
            {
                pos++;
                while (true)
                {
                    if (pos >= s.Length || s[pos] is '\n' or '\r')
                    {
                        throw new ParseFailure(start, "Unterminated string");
                    }

                    if (s[pos] == first)
                    {
                        break;
                    }

                    pos += s[pos] == '\\' ? (pos + 2 < s.Length && s[pos + 1] == '\r' && s[pos + 2] == '\n' ? 3 : 2) : 1;
                }

                return new Token(Kind.String, start, pos + 1, newline);
            }

            if (first == '`')
            {
                return ScanTemplate(start, start + 1, newline);
            }

            if (first == '>')
            {
                return new Token(Kind.Punctuator, start, start + 1, newline);
            }

            foreach (var punctuator in Punctuators)
            {
                if (Follows(pos, punctuator) && !(punctuator == "?." && pos + 2 < s.Length && char.IsAsciiDigit(s[pos + 2])))
                {
                    return new Token(Kind.Punctuator, start, start + punctuator.Length, newline);
                }
            }

            if ("{}()[];,<+-*/%&|^!~?:=.@".Contains(first, StringComparison.Ordinal))
            {
                return new Token(Kind.Punctuator, start, start + 1, newline);
            }

            throw new ParseFailure(start, $"Unexpected character '{first}'");
        }

        private int ScanIdentifier(int pos)
        {
            var s = _src;
            while (pos < s.Length && IsIdentifierPart(s[pos]))
            {
                if (s[pos] == '\\')
                {
                    pos += 2;
                    if (pos < s.Length && s[pos] == '{')
                    {
                        var close = s.IndexOf('}', pos);
                        pos = close < 0 ? s.Length : close + 1;
                    }
                    else
                    {
                        pos += 4;
                    }

                    pos = Math.Min(pos, s.Length);
                }
                else
                {
                    pos++;
                }
            }

            return pos;
        }

        private int ScanNumber(int pos)
        {
            var s = _src;
            bool Has(int i) => i < s.Length;
            if (s[pos] == '0' && Has(pos + 1) && s[pos + 1] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B')
            {
                pos += 2;
                while (Has(pos) && (char.IsAsciiHexDigit(s[pos]) || s[pos] == '_'))
                {
                    pos++;
                }
            }
            else
            {
                while (Has(pos) && (char.IsAsciiDigit(s[pos]) || s[pos] == '_'))
                {
                    pos++;
                }

                if (Has(pos) && s[pos] == '.')
                {
                    pos++;
                    while (Has(pos) && (char.IsAsciiDigit(s[pos]) || s[pos] == '_'))
                    {
                        pos++;
                    }
                }

                if (Has(pos) && s[pos] is 'e' or 'E')
                {
                    pos++;
                    if (Has(pos) && s[pos] is '+' or '-')
                    {
                        pos++;
                    }

                    while (Has(pos) && char.IsAsciiDigit(s[pos]))
                    {
                        pos++;
                    }
                }
            }

            if (Has(pos) && s[pos] == 'n')
            {
                pos++;
            }

            return pos;
        }

        /// <summary>A template part from <paramref name="pos"/> (just after <c>`</c> or <c>}</c>) to <c>`</c> or <c>${</c>.</summary>
        private Token ScanTemplate(int start, int pos, bool newline)
        {
            var s = _src;
            while (pos < s.Length)
            {
                switch (s[pos])
                {
                    case '\\':
                        pos += 2;
                        break;
                    case '`':
                        return new Token(Kind.Template, start, pos + 1, newline);
                    case '$' when pos + 1 < s.Length && s[pos + 1] == '{':
                        return new Token(Kind.Template, start, pos + 2, newline, TemplateHead: true);
                    default:
                        pos++;
                        break;
                }
            }

            throw new ParseFailure(start, "Unterminated template literal");
        }

        /// <summary>Rescans a <c>/</c> or <c>/=</c> token as a regular expression literal.</summary>
        private Token ScanRegex(Token token)
        {
            var s = _src;
            var pos = token.Start + 1;
            var inClass = false;
            while (true)
            {
                if (pos >= s.Length || IsLineTerminator(s[pos]))
                {
                    throw new ParseFailure(token.Start, "Unterminated regular expression");
                }

                var c = s[pos];
                if (c == '\\')
                {
                    pos += 2;
                    continue;
                }

                pos++;
                if (c == '[')
                {
                    inClass = true;
                }
                else if (c == ']')
                {
                    inClass = false;
                }
                else if (c == '/' && !inClass)
                {
                    break;
                }
            }

            while (pos < s.Length && IsIdentifierPart(s[pos]))
            {
                pos++;
            }

            return token with { Kind = Kind.Regex, End = pos };
        }
    }
}
