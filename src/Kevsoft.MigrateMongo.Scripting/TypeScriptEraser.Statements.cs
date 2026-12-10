namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
