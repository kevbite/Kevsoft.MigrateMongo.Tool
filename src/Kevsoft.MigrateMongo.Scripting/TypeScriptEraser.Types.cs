namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
