namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
