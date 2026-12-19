using System.Globalization;

namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
