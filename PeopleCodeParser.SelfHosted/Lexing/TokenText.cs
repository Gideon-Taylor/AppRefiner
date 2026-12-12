namespace PeopleCodeParser.SelfHosted.Lexing;

/// <summary>Joins a run of tokens back into readable PeopleCode, for diagnostics that quote the fix.</summary>
public static class TokenText
{
    /// <summary>
    /// The tokens from <paramref name="first"/> to <paramref name="last"/> (inclusive, by reference in
    /// <paramref name="tokens"/>) as one line of text: comments and line breaks dropped, single spaces between
    /// tokens except around <c>( ) [ ] , . :</c>, after a unary minus and before a call's <c>(</c>.
    /// Null when either token isn't in the list.
    /// </summary>
    public static string? Join(IReadOnlyList<Token> tokens, Token first, Token last)
    {
        int start = IndexOf(tokens, first), end = IndexOf(tokens, last);
        if (start < 0 || end < start)
            return null;

        var text = new System.Text.StringBuilder();
        Token? previous = null;
        Token? beforePrevious = null;
        for (int i = start; i <= end; i++)
        {
            var token = tokens[i];
            if (token.Type.IsTrivia() || token.Type == TokenType.EndOfFile)
                continue;
            if (previous != null && !Tight(beforePrevious, previous, token))
                text.Append(' ');
            text.Append(token.Text);
            beforePrevious = previous;
            previous = token;
        }
        return text.ToString();
    }

    private static bool Tight(Token? beforePrevious, Token previous, Token token)
    {
        if (token.Type is TokenType.RightParen or TokenType.RightBracket or TokenType.Comma or TokenType.Dot or TokenType.Colon)
            return true;
        if (previous.Type is TokenType.LeftParen or TokenType.LeftBracket or TokenType.Dot or TokenType.Colon)
            return true;
        // a call: F(, &o.M(, but not Not ( or And (
        if (token.Type is TokenType.LeftParen or TokenType.LeftBracket && previous.Type.IsIdentifier())
            return true;
        // unary minus: nothing before it that ends a value
        if (previous.Type == TokenType.Minus && !EndsValue(beforePrevious))
            return true;
        return false;
    }

    private static bool EndsValue(Token? token) =>
        token != null && (token.Type.IsIdentifier() || token.Type.IsLiteral()
                          || token.Type is TokenType.RightParen or TokenType.RightBracket);

    private static int IndexOf(IReadOnlyList<Token> tokens, Token token)
    {
        // Tokens are in source order: binary search by position, then confirm by reference
        int lo = 0, hi = tokens.Count - 1;
        int target = token.SourceSpan.Start.ByteIndex;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            int at = tokens[mid].SourceSpan.Start.ByteIndex;
            if (at < target) lo = mid + 1;
            else if (at > target) hi = mid - 1;
            else
            {
                for (int i = mid; i >= 0 && tokens[i].SourceSpan.Start.ByteIndex == target; i--)
                    if (ReferenceEquals(tokens[i], token)) return i;
                for (int i = mid + 1; i < tokens.Count && tokens[i].SourceSpan.Start.ByteIndex == target; i++)
                    if (ReferenceEquals(tokens[i], token)) return i;
                break;
            }
        }
        for (int i = 0; i < tokens.Count; i++)
            if (ReferenceEquals(tokens[i], token)) return i;
        return -1;
    }
}
