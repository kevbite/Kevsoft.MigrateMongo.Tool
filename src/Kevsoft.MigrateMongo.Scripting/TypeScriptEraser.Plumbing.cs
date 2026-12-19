using System.Globalization;
using System.Runtime.CompilerServices;

namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
