namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
