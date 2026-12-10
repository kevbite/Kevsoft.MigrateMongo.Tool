namespace Kevsoft.MigrateMongo.Scripting;

internal static partial class TypeScriptEraser
{
    private sealed partial class Eraser
    {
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
    }
}
