using System.Globalization;
using System.Text;

namespace PeopleCodeParser.SelfHosted.Lexing;

/// <summary>
/// Self-hosted lexer for PeopleCode that produces tokens from source text
/// </summary>
public class PeopleCodeLexer
{
    private readonly string _source;
    private readonly int[] _charToByteIndex;
    private int _position;
    private int _line = 1;
    private int _column = 1;
    private readonly List<LexError> _errors = new();

    // Interpolated string state
    private LexerMode _mode = LexerMode.Normal;
    private int _braceDepth = 0; // Track brace depth in interpolation expressions
    private int _parenDepth = 0; // Track paren depth in interpolation expressions
    private int _bracketDepth = 0; // Track bracket depth in interpolation expressions

    // Keyword mapping for fast lookup
    private static readonly Dictionary<string, TokenType> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        // Core keywords
        { "ABSTRACT", TokenType.Abstract },
        { "ALIAS", TokenType.Alias },
        { "AND", TokenType.And },
        { "ANY", TokenType.Any },
        { "ARRAY", TokenType.Array },
        { "ARRAY2", TokenType.Array2 },
        { "ARRAY3", TokenType.Array3 },
        { "ARRAY4", TokenType.Array4 },
        { "ARRAY5", TokenType.Array5 },
        { "ARRAY6", TokenType.Array6 },
        { "ARRAY7", TokenType.Array7 },
        { "ARRAY8", TokenType.Array8 },
        { "ARRAY9", TokenType.Array9 },
        { "AS", TokenType.As },
        { "BOOLEAN", TokenType.Boolean },
        { "BREAK", TokenType.Break },
        { "CATCH", TokenType.Catch },
        { "CLASS", TokenType.Class },
        { "COMPONENT", TokenType.Component },
        { "COMPONENTLIFE", TokenType.ComponentLife },
        { "PANELGROUP", TokenType.Component },
        { "CONSTANT", TokenType.Constant },
        { "CONTINUE", TokenType.Continue },
        { "CREATE", TokenType.Create },
        { "DATE", TokenType.Date },
        { "DATETIME", TokenType.DateTime },
        { "DECLARE", TokenType.Declare },
        { "DOC", TokenType.Doc },
        { "ELSE", TokenType.Else },
        { "ERROR", TokenType.Error },
        { "EVALUATE", TokenType.Evaluate },
        { "EXCEPTION", TokenType.Exception },
        { "EXIT", TokenType.Exit },
        { "EXTENDS", TokenType.Extends },
        { "FLOAT", TokenType.Float },
        { "FOR", TokenType.For },
        { "FUNCTION", TokenType.Function },
        { "GET", TokenType.Get },
        { "GLOBAL", TokenType.Global },
        { "IF", TokenType.If },
        { "IMPLEMENTS", TokenType.Implements },
        { "IMPORT", TokenType.Import },
        { "INSTANCE", TokenType.Instance },
        { "INTEGER", TokenType.Integer },
        { "INTERFACE", TokenType.Interface },
        { "LIBRARY", TokenType.Library },
        { "LOCAL", TokenType.Local },
        { "METHOD", TokenType.Method },
        { "NOT", TokenType.Not },
        { "NULL", TokenType.Null },
        { "NUMBER", TokenType.Number },
        { "OF", TokenType.Of },
        { "OR", TokenType.Or },
        { "OUT", TokenType.Out },
        { "PEOPLECODE", TokenType.PeopleCode },
        { "PRIVATE", TokenType.Private },
        { "PROPERTY", TokenType.Property },
        { "PROTECTED", TokenType.Protected },
        { "READONLY", TokenType.ReadOnly },
        { "REF", TokenType.Ref },
        { "REPEAT", TokenType.Repeat },
        { "RETURN", TokenType.Return },
        { "RETURNS", TokenType.Returns },
        { "SET", TokenType.Set },
        { "STEP", TokenType.Step },
        { "STRING", TokenType.String },
        { "THEN", TokenType.Then },
        { "THROW", TokenType.Throw },
        { "TIME", TokenType.Time },
        { "TO", TokenType.To },
        { "TRY", TokenType.Try },
        { "UNTIL", TokenType.Until },
        { "VALUE", TokenType.Value },
        { "WARNING", TokenType.Warning },
        { "WHEN", TokenType.When },
        { "WHEN-OTHER", TokenType.WhenOther },
        { "WHILE", TokenType.While },

        // END keywords
        { "END-CLASS", TokenType.EndClass },
        { "END-EVALUATE", TokenType.EndEvaluate },
        { "END-FOR", TokenType.EndFor },
        { "END-FUNCTION", TokenType.EndFunction },
        { "END-GET", TokenType.EndGet },
        { "END-IF", TokenType.EndIf },
        { "END-INTERFACE", TokenType.EndInterface },
        { "END-METHOD", TokenType.EndMethod },
        { "END-SET", TokenType.EndSet },
        { "END-TRY", TokenType.EndTry },
        { "END-WHILE", TokenType.EndWhile }
    };

    // Record event mapping
    private static readonly HashSet<string> RecordEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "FIELDDEFAULT", "FIELDEDIT", "FIELDCHANGE", "FIELDFORMULA",
        "ROWINIT", "ROWINSERT", "ROWDELETE", "ROWSELECT",
        "SAVEEDIT", "SAVEPRECHANGE", "SAVEPOSTCHANGE",
        "SEARCHINIT", "SEARCHSAVE", "WORKFLOW", "PREPOPUP"
    };

    // System variable patterns (starting with %)
    private static readonly HashSet<string> SystemVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "%ALLOWNOTIFICATION", "%ALLOWRECIPIENTLOOKUP", "%APPLICATIONLOGFENCE", "%ASOFDATE",
        "%AUTHENTICATIONTOKEN", "%BPNAME", "%CLIENTDATE", "%CLIENTTIMEZONE", "%COMPINTFCNAME",
        "%COMPONENT", "%CONTENTID", "%CONTENTTYPE", "%COPYRIGHT", "%CURRENCY", "%DATE",
        "%DATETIME", "%DBNAME", "%DBSERVERNAME", "%DBTYPE", "%EMAILADDRESS", "%EMPLOYEEID",
        "%EXTERNALAUTHINFO", "%FILEPATH", "%HPTABNAME", "%IMPORT", "%INTBROKER",
        "%ISMULTILANGUAGEENABLED", "%LANGUAGE", "%LANGUAGE_BASE", "%LANGUAGE_DATA",
        "%LANGUAGE_USER", "%LOCALNODE", "%MAP_MARKET", "%MARKET", "%MAXMESSAGESIZE",
        "%MAXNBRSEGMENTS", "%MENU", "%MODE", "%NAVIGATORHOMEPERMISSIONLIST", "%NODE",
        "%OPERATORCLASS", "%OPERATORID", "%OPERATORROWLEVELSECURITYCLASS", "%OUTDESTFORMAT",
        "%OUTDESTTYPE", "%PAGE", "%PANEL", "%PANELGROUP", "%PASSWORDEXPIRED", "%PERFTIME",
        "%PERMISSIONLISTS", "%PID", "%PORTAL", "%PRIMARYPERMISSIONLIST",
        "%PROCESSPROFILEPERMISSIONLIST", "%PSAUTHRESULT", "%REQUEST", "%RESPONSE",
        "%RESULTDOCUMENT", "%ROLES", "%ROWSECURITYPERMISSIONLIST", "%RUNNINGINPORTAL",
        "%SERVERTIMEZONE", "%SESSION", "%SIGNONUSERID", "%SIGNONUSERPSWD",
        "%SMTPBLACKBERRYREPLYTO", "%SMTPGUARANTEED", "%SMTPSENDER", "%SQLROWS",
        "%THIS", "%TIME", "%TRANSFORMDATA", "%USERDESCRIPTION", "%USERID",
        "%WLINSTANCEID", "%WLNAME"
    };

    public PeopleCodeLexer(string source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));

        // Pre-compute character position to byte position mapping for efficient lookup
        // Use single UTF-8 encoding operation for accuracy and performance
        _charToByteIndex = new int[source.Length + 1];
        var utf8Bytes = Encoding.UTF8.GetBytes(source);
        
        int charIndex = 0;
        int byteIndex = 0;
        
        // Build mapping by iterating through UTF-8 bytes and tracking character boundaries
        while (charIndex < source.Length && byteIndex < utf8Bytes.Length)
        {
            _charToByteIndex[charIndex] = byteIndex;

            // Handle surrogate pairs (high + low surrogate = 1 Unicode character)
            if (char.IsHighSurrogate(source[charIndex]) && charIndex + 1 < source.Length && char.IsLowSurrogate(source[charIndex + 1]))
            {
                // Both surrogates point to the same byte position
                _charToByteIndex[charIndex + 1] = byteIndex;

                // Determine actual byte length by examining the UTF-8 bytes
                int bytesForPair = 4; // Default for U+10000-U+10FFFF range

                // Verify by checking the actual UTF-8 sequence if possible
                if (byteIndex + 3 < utf8Bytes.Length)
                {
                    var firstByte = utf8Bytes[byteIndex];
                    if ((firstByte & 0xF8) == 0xF0) // Valid 4-byte sequence start
                    {
                        bytesForPair = 4;
                    }
                    else if ((firstByte & 0xF0) == 0xE0) // 3-byte sequence (shouldn't happen for surrogates)
                    {
                        bytesForPair = 3;
                    }
                    else if ((firstByte & 0xE0) == 0xC0) // 2-byte sequence (shouldn't happen for surrogates)
                    {
                        bytesForPair = 2;
                    }
                    else // Invalid or 1-byte (shouldn't happen for surrogates)
                    {
                        bytesForPair = 1;
                    }
                }

                charIndex += 2; // Skip both high and low surrogate
                byteIndex += bytesForPair;
            }
            else
            {
                // Regular character - determine byte length from first byte
                var firstByte = utf8Bytes[byteIndex];
                int bytesForChar;

                if ((firstByte & 0x80) == 0) // 0xxxxxxx - 1 byte (ASCII)
                    bytesForChar = 1;
                else if ((firstByte & 0xE0) == 0xC0) // 110xxxxx - 2 bytes
                    bytesForChar = 2;
                else if ((firstByte & 0xF0) == 0xE0) // 1110xxxx - 3 bytes
                    bytesForChar = 3;
                else if ((firstByte & 0xF8) == 0xF0) // 11110xxx - 4 bytes
                    bytesForChar = 4;
                else
                    bytesForChar = 1; // Invalid UTF-8, treat as single byte

                charIndex++;
                byteIndex += bytesForChar;
            }
        }
        
        // Set final positions
        _charToByteIndex[source.Length] = utf8Bytes.Length;

        _position = 0;
        // Zero-based lines and columns throughout, matching Scintilla and all consumers
        _line = 0;
        _column = 0;
    }

    /// <summary>
    /// Errors encountered during lexing
    /// </summary>
    public IReadOnlyList<LexError> Errors => _errors.AsReadOnly();

    /// <summary>
    /// True if at end of source
    /// </summary>
    public bool IsAtEnd => _position >= _source.Length;

    /// <summary>
    /// Current character (null if at end)
    /// </summary>
    private char CurrentChar => IsAtEnd ? '\0' : _source[_position];

    /// <summary>
    /// Peek ahead at next character
    /// </summary>
    private char PeekChar(int offset = 1)
    {
        var peekPos = _position + offset;
        return peekPos >= _source.Length ? '\0' : _source[peekPos];
    }

    /// <summary>
    /// Advance to next character and return it
    /// </summary>
    private char Advance()
    {
        if (IsAtEnd) return '\0';

        var ch = _source[_position++];
        if (ch == '\n')
        {
            _line++;
            _column = 0; // Zero-based columns, consistent with the first line
        }
        else if (ch != '\r') // Don't advance column for \r in \r\n
        {
            _column++;
        }

        return ch;
    }

    /// <summary>
    /// Get current source position
    /// </summary>
    private SourcePosition CurrentPosition => new(_position, _charToByteIndex[_position], _line, _column);

    /// <summary>
    /// Create a source span from start position to current position
    /// </summary>
    private SourceSpan CreateSpan(SourcePosition start)
    {
        return new SourceSpan(start, CurrentPosition);
    }

    /// <summary>
    /// Add an error
    /// </summary>
    private void AddError(string message, SourcePosition? position = null)
    {
        _errors.Add(new LexError(message, position ?? CurrentPosition));
    }

    /// <summary>
    /// Tokenize the entire source and return all tokens
    /// </summary>
    public List<Token> TokenizeAll()
    {
        var tokens = new List<Token>();

        while (!IsAtEnd)
        {
            var token = NextToken();
            if (token != null)
            {
                // For TokenizeAll(), flatten comment trivia as separate tokens (but not whitespace)
                foreach (var trivia in token.LeadingTrivia)
                {
                    if (trivia.Type != TokenType.Whitespace)
                    {
                        tokens.Add(trivia);
                    }
                }

                tokens.Add(token);
            }
        }

        // Add EOF token, attaching any trailing comments as its leading trivia so they
        // remain reachable from the trivia-filtered token stream the parser keeps
        var eofToken = Token.CreateEof(CurrentPosition);
        var firstTrailingComment = tokens.Count;
        while (firstTrailingComment > 0 && tokens[firstTrailingComment - 1].Type.IsCommentType())
        {
            firstTrailingComment--;
        }
        for (int i = firstTrailingComment; i < tokens.Count; i++)
        {
            eofToken.AddLeadingTrivia(tokens[i]);
        }
        tokens.Add(eofToken);

        return tokens;
    }

    /// <summary>
    /// Get the next token from the source
    /// </summary>
    public Token? NextToken()
    {
        // Handle interpolated string modes first (mode-aware lexing)
        if (_mode == LexerMode.InterpolatedString)
        {
            return NextTokenInInterpolatedStringMode();
        }
        else if (_mode == LexerMode.InterpolationExpression)
        {
            return NextTokenInInterpolationExpressionMode();
        }

        // Collect leading trivia (whitespace and comments)
        var leadingTrivia = new List<Token>();

        while (!IsAtEnd)
        {
            if (char.IsWhiteSpace(CurrentChar))
            {
                leadingTrivia.Add(ScanWhitespace());
            }
            else if (CurrentChar == '/' && PeekChar() == '*')
            {
                leadingTrivia.Add(ScanBlockComment());
            }
            else if (CurrentChar == '<' && PeekChar() == '*')
            {
                leadingTrivia.Add(ScanNestedComment());
            }
            else if (IsRemComment())
            {
                leadingTrivia.Add(ScanRemComment());
            }
            else
            {
                break; // Found non-trivia token
            }
        }

        if (IsAtEnd)
        {
            // If we have collected trivia but reached EOF, return the last non-whitespace
            // trivia as a token, carrying any earlier comments as its leading trivia so
            // TokenizeAll's flattening preserves them all
            for (int i = leadingTrivia.Count - 1; i >= 0; i--)
            {
                if (leadingTrivia[i].Type != TokenType.Whitespace)
                {
                    var lastComment = leadingTrivia[i];
                    for (int j = 0; j < i; j++)
                    {
                        if (leadingTrivia[j].Type != TokenType.Whitespace)
                        {
                            lastComment.AddLeadingTrivia(leadingTrivia[j]);
                        }
                    }
                    return lastComment;
                }
            }
            return null;
        }

        var start = CurrentPosition;
        var ch = CurrentChar;

        // Handle different character types
        Token? token = ch switch
        {
            // Special operators
            '/' when PeekChar() == '+' => ScanSlashPlus(),

            // Operators and punctuation
            // '+/' followed by '*' is '+' then a block comment, not the annotation-close operator
            '+' when PeekChar() == '/' && PeekChar(2) != '*' => ScanPlusSlash(),
            '+' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.PlusEqual),
            '+' => ScanSingleCharOperator(TokenType.Plus),

            '-' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.MinusEqual),
            '-' => ScanSingleCharOperator(TokenType.Minus),

            '*' when PeekChar() == '*' => ScanTwoCharOperator(TokenType.Power),
            '*' => ScanSingleCharOperator(TokenType.Star),

            '/' => ScanSingleCharOperator(TokenType.Div),

            '=' => ScanSingleCharOperator(TokenType.Equal),

            '<' when PeekChar() == '>' => ScanTwoCharOperator(TokenType.NotEqual),
            '<' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.LessThanOrEqual),
            '<' => ScanSingleCharOperator(TokenType.LessThan),

            '>' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.GreaterThanOrEqual),
            '>' => ScanSingleCharOperator(TokenType.GreaterThan),

            '!' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.NotEqual),

            '|' when PeekChar() == '|' => ScanTwoCharOperator(TokenType.DirectiveOr),
            '|' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.PipeEqual),
            '|' => ScanSingleCharOperator(TokenType.Pipe),

            '(' => ScanSingleCharOperator(TokenType.LeftParen),
            ')' => ScanSingleCharOperator(TokenType.RightParen),
            '[' => ScanSingleCharOperator(TokenType.LeftBracket),
            ']' => ScanSingleCharOperator(TokenType.RightBracket),
            ';' => ScanSingleCharOperator(TokenType.Semicolon),
            ',' => ScanSingleCharOperator(TokenType.Comma),
            '.' => ScanSingleCharOperator(TokenType.Dot),
            ':' => ScanSingleCharOperator(TokenType.Colon),
            '@' => ScanSingleCharOperator(TokenType.At),

            // String literals
            '"' => ScanStringLiteral('"'),
            '\'' => ScanStringLiteral('\''),

            // Numbers
            _ when char.IsDigit(ch) => ScanNumber(),

            // Identifiers, keywords, and variables
            '&' when PeekChar() == '&' => ScanTwoCharOperator(TokenType.DirectiveAnd),
            '&' => ScanUserVariable(),
            '%' => ScanSystemIdentifier(),
            '#' when IsDirectiveStart() => ScanDirective(),
            '^' => ScanSingleCharOperator(TokenType.Caret),

            // Interpolated strings - check for $" before treating $ as identifier
            '$' when PeekChar() == '"' => ScanInterpolatedStringStart(),

            // Letters and identifiers
            _ when char.IsLetter(ch) || ch == '_' || ch == '$' || ch == '#' => ScanIdentifierOrKeyword(),

            _ => ScanInvalidCharacter()
        };

        // Attach leading trivia to the token
        if (token != null)
        {
            foreach (var trivia in leadingTrivia)
            {
                token.AddLeadingTrivia(trivia);
            }
        }

        return token;
    }

    private Token ScanWhitespace()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        while (!IsAtEnd && char.IsWhiteSpace(CurrentChar))
        {
            sb.Append(Advance());
        }

        return Token.CreateTrivia(TokenType.Whitespace, sb.ToString(), CreateSpan(start));
    }

    private Token ScanSingleCharOperator(TokenType type)
    {
        var start = CurrentPosition;
        var ch = Advance();
        return Token.CreateOperator(type, ch.ToString(), CreateSpan(start));
    }

    private Token ScanTwoCharOperator(TokenType type)
    {
        var start = CurrentPosition;
        var ch1 = Advance();
        var ch2 = Advance();
        return Token.CreateOperator(type, new string(new[] { ch1, ch2 }), CreateSpan(start));
    }

    private Token ScanSlashPlus()
    {
        var start = CurrentPosition;
        Advance(); // '/'
        Advance(); // '+'
        return Token.CreateOperator(TokenType.SlashPlus, "/+", CreateSpan(start));
    }

    private Token ScanPlusSlash()
    {
        var start = CurrentPosition;
        Advance(); // '+'
        Advance(); // '/'
        return Token.CreateOperator(TokenType.PlusSlash, "+/", CreateSpan(start));
    }

    private bool IsInCommentContext()
    {
        // Check if we're at the start of a line or after a semicolon
        if (_position == 0) return true;

        // Look backward for context
        for (int i = _position - 1; i >= 0; i--)
        {
            var ch = _source[i];
            if (ch == '\n' || ch == '\r')
                return true; // Start of line
            if (ch == ';')
                return true; // After statement separator
            if (!char.IsWhiteSpace(ch))
            {
                // REM is also valid mid-line after THEN/ELSE and after a closing comment
                if (ch == '/' && i > 0 && _source[i - 1] == '*')
                    return true; // End of a block comment
                if (ch == '>' && i > 0 && _source[i - 1] == '*')
                    return true; // End of a nested comment
                return EndsWithKeyword(i, "then") || EndsWithKeyword(i, "else");
            }
        }

        return true; // Beginning of file
    }

    /// <summary>
    /// True if the source text ending at endIndex (inclusive) is the given keyword
    /// with a word boundary before it
    /// </summary>
    private bool EndsWithKeyword(int endIndex, string keyword)
    {
        var startIndex = endIndex - keyword.Length + 1;
        if (startIndex < 0)
            return false;
        if (string.Compare(_source, startIndex, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return false;
        if (startIndex > 0 && IsIdentifierChar(_source[startIndex - 1]))
            return false;
        return true;
    }

    private bool IsRemComment()
    {
        // First, check if we're in a context where REM comments are valid
        if (!IsInCommentContext())
            return false;

        // Also check for "REMARK"
        if (_position + 5 < _source.Length)
        {
            var text = _source.Substring(_position, 6).ToUpperInvariant();
            if (text == "REMARK")
            {
                var next = _position + 6 < _source.Length ? _source[_position + 6] : '\0';
                return next == '\0' || char.IsWhiteSpace(next) || char.IsSymbol(next) || char.IsPunctuation(next);
            }
        }

        // Check if this looks like "REM" or "REMARK"
        if (_position + 2 < _source.Length)
        {
            var text = _source.Substring(_position, 3).ToUpperInvariant();
            if (text == "REM")
            {
                // Must be followed by space, end of input, or 'A' (for REMARK)
                var next = _position + 3 < _source.Length ? _source[_position + 3] : '\0';
                return next == '\0' || char.IsWhiteSpace(next)  || char.IsSymbol(next) || char.IsPunctuation(next);
            }
        }
        
        return false;
    }

    private Token ScanRemComment()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        // Scan "REM" or "REMARK"
        while (!IsAtEnd && char.IsLetter(CurrentChar))
        {
            sb.Append(Advance());
        }

        // Scan until semicolon
        while (!IsAtEnd && CurrentChar != ';')
        {
            sb.Append(Advance());
        }

        if (!IsAtEnd && CurrentChar == ';')
        {
            sb.Append(Advance());
        }
        else
        {
            AddError("Unterminated REM comment", start);
        }

        return Token.CreateTrivia(TokenType.LineComment, sb.ToString(), CreateSpan(start));
    }

    private Token ScanBlockComment()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        Advance(); // '/'
        Advance(); // '*'
        sb.Append("/*");

        // Check if this is an API comment (/** but not /**/)
        var isApiComment = CurrentChar == '*' && PeekChar() != '/';
        if (isApiComment)
        {
            sb.Append(Advance()); // Additional '*'
        }

        var terminated = false;
        while (!IsAtEnd)
        {
            if (CurrentChar == '*' && PeekChar() == '/')
            {
                sb.Append(Advance()); // '*'
                sb.Append(Advance()); // '/'
                terminated = true;
                break;
            }
            sb.Append(Advance());
        }

        if (!terminated)
        {
            AddError("Unterminated block comment", start);
        }

        var tokenType = isApiComment ? TokenType.ApiComment : TokenType.BlockComment;
        return Token.CreateTrivia(tokenType, sb.ToString(), CreateSpan(start));
    }

    private Token ScanNestedComment()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();
        var depth = 0;

        while (!IsAtEnd)
        {
            if (CurrentChar == '<' && PeekChar() == '*')
            {
                depth++;
                sb.Append(Advance()); // '<'
                sb.Append(Advance()); // '*'
            }
            else if (CurrentChar == '*' && PeekChar() == '>')
            {
                sb.Append(Advance()); // '*'
                sb.Append(Advance()); // '>'
                depth--;
                if (depth == 0) break;
            }
            else
            {
                sb.Append(Advance());
            }
        }

        if (depth > 0)
        {
            AddError("Unterminated nested comment", start);
        }

        return Token.CreateTrivia(TokenType.NestedComment, sb.ToString(), CreateSpan(start));
    }

    private Token ScanStringLiteral(char quote)
    {
        var start = CurrentPosition;
        var rawText = new StringBuilder();
        var value = new StringBuilder();

        rawText.Append(Advance()); // Opening quote

        // App Designer accepts (and saves) a line break directly after the opening quote:
        //   %Response.Write("
        //   text" | &x);
        // The string then starts with a line feed (Char(10) only, verified in App Designer, though
        // the editor's text has CRLF). Anywhere else a line break still ends the literal below.
        if (CurrentChar is '\n' or '\r')
        {
            if (CurrentChar == '\r' && PeekChar() == '\n')
                rawText.Append(Advance());
            rawText.Append(Advance());
            value.Append('\n');
        }

        var terminated = false;
        while (!IsAtEnd)
        {
            if (CurrentChar == quote)
            {
                if (PeekChar() == quote)
                {
                    // Escaped quote - add both to raw text, one to value
                    rawText.Append(Advance()); // First quote
                    rawText.Append(Advance()); // Second quote
                    value.Append(quote); // Single quote in value
                }
                else
                {
                    // End of string
                    terminated = true;
                    break;
                }
            }
            else if (CurrentChar is '\n' or '\r')
            {
                // Plain string literals are single-line: recover at end of line so a
                // stray quote does not re-tokenize the rest of the program
                break;
            }
            else
            {
                var ch = Advance();
                rawText.Append(ch);
                value.Append(ch);
            }
        }

        if (!terminated)
        {
            AddError("Unterminated string literal", start);
            return Token.CreateLiteral(TokenType.StringLiteral, rawText.ToString(), CreateSpan(start), value.ToString());
        }

        rawText.Append(Advance()); // Closing quote

        return Token.CreateLiteral(TokenType.StringLiteral, rawText.ToString(), CreateSpan(start), value.ToString());
    }

    /// <summary>
    /// Scan the start of an interpolated string: $"text
    /// Called when we encounter $"
    /// </summary>
    private Token ScanInterpolatedStringStart()
    {
        var start = CurrentPosition;
        var rawText = new StringBuilder();
        var value = new StringBuilder();

        // Consume $"
        rawText.Append(Advance()); // $
        rawText.Append(Advance()); // "

        // Enter interpolated string mode
        _mode = LexerMode.InterpolatedString;

        // Scan string content until { or " or EOL
        while (!IsAtEnd)
        {
            var ch = CurrentChar;

            // Check for EOL - recovery point
            if (ch == '\n' || ch == '\r')
            {
                AddError("Unterminated interpolated string");
                _mode = LexerMode.Normal;
                return Token.CreateLiteral(TokenType.InterpStringUnterminated, rawText.ToString(), CreateSpan(start), value.ToString());
            }

            // Check for closing quote
            if (ch == '"')
            {
                // Check for escaped quote ""
                if (PeekChar() == '"')
                {
                    rawText.Append(Advance()); // First "
                    rawText.Append(Advance()); // Second "
                    value.Append('"');
                }
                else
                {
                    // End of interpolated string (no interpolations)
                    _mode = LexerMode.Normal;
                    return Token.CreateLiteral(TokenType.InterpStringStart, rawText.ToString(), CreateSpan(start), value.ToString());
                }
            }
            // Check for start of interpolation
            else if (ch == '{')
            {
                // Check for escaped brace {{
                if (PeekChar() == '{')
                {
                    rawText.Append(Advance()); // First {
                    rawText.Append(Advance()); // Second {
                    value.Append('{');
                }
                else
                {
                    // Start of interpolation expression
                    // Return the string fragment before the {
                    return Token.CreateLiteral(TokenType.InterpStringStart, rawText.ToString(), CreateSpan(start), value.ToString());
                }
            }
            // Check for escaped brace }}
            else if (ch == '}')
            {
                if (PeekChar() == '}')
                {
                    rawText.Append(Advance()); // First }
                    rawText.Append(Advance()); // Second }
                    value.Append('}');
                }
                else
                {
                    // Unexpected }, just consume it
                    rawText.Append(Advance());
                    value.Append(ch);
                }
            }
            else
            {
                rawText.Append(Advance());
                value.Append(ch);
            }
        }

        // Hit EOF
        AddError("Unterminated interpolated string");
        _mode = LexerMode.Normal;
        return Token.CreateLiteral(TokenType.InterpStringUnterminated, rawText.ToString(), CreateSpan(start), value.ToString());
    }

    /// <summary>
    /// Get next token when in interpolated string mode
    /// </summary>
    private Token? NextTokenInInterpolatedStringMode()
    {
        var start = CurrentPosition;
        var ch = CurrentChar;

        // Check for { (start of interpolation)
        if (ch == '{')
        {
            Advance();
            _mode = LexerMode.InterpolationExpression;
            _braceDepth = 0;
            _parenDepth = 0;
            _bracketDepth = 0;
            return new Token(TokenType.LeftBrace, "{", CreateSpan(start));
        }

        // Otherwise, scan string content until { or " or EOL
        return ScanInterpolatedStringContent();
    }

    /// <summary>
    /// Scan string content in interpolated string mode (middle or end)
    /// </summary>
    private Token ScanInterpolatedStringContent()
    {
        var start = CurrentPosition;
        var rawText = new StringBuilder();
        var value = new StringBuilder();

        while (!IsAtEnd)
        {
            var ch = CurrentChar;

            // Check for EOL - recovery point
            if (ch == '\n' || ch == '\r')
            {
                AddError("Unterminated interpolated string");
                _mode = LexerMode.Normal;
                return Token.CreateLiteral(TokenType.InterpStringUnterminated, rawText.ToString(), CreateSpan(start), value.ToString());
            }

            // Check for closing quote
            if (ch == '"')
            {
                // Check for escaped quote ""
                if (PeekChar() == '"')
                {
                    rawText.Append(Advance()); // First "
                    rawText.Append(Advance()); // Second "
                    value.Append('"');
                }
                else
                {
                    // End of interpolated string
                    rawText.Append(Advance()); // Consume closing "
                    _mode = LexerMode.Normal;
                    return Token.CreateLiteral(TokenType.InterpStringEnd, rawText.ToString(), CreateSpan(start), value.ToString());
                }
            }
            // Check for start of next interpolation
            else if (ch == '{')
            {
                // Check for escaped brace {{
                if (PeekChar() == '{')
                {
                    rawText.Append(Advance()); // First {
                    rawText.Append(Advance()); // Second {
                    value.Append('{');
                }
                else
                {
                    // Start of next interpolation
                    // Return the string fragment before the {
                    return Token.CreateLiteral(TokenType.InterpStringMid, rawText.ToString(), CreateSpan(start), value.ToString());
                }
            }
            // Check for escaped brace }}
            else if (ch == '}')
            {
                if (PeekChar() == '}')
                {
                    rawText.Append(Advance()); // First }
                    rawText.Append(Advance()); // Second }
                    value.Append('}');
                }
                else
                {
                    // Unexpected }, just consume it
                    rawText.Append(Advance());
                    value.Append(ch);
                }
            }
            else
            {
                rawText.Append(Advance());
                value.Append(ch);
            }
        }

        // Hit EOF
        AddError("Unterminated interpolated string");
        _mode = LexerMode.Normal;
        return Token.CreateLiteral(TokenType.InterpStringUnterminated, rawText.ToString(), CreateSpan(start), value.ToString());
    }

    /// <summary>
    /// Get next token when in interpolation expression mode
    /// </summary>
    private Token? NextTokenInInterpolationExpressionMode()
    {
        // Check for EOL - recovery point
        if (CurrentChar == '\n' || CurrentChar == '\r')
        {
            AddError("Unterminated interpolation expression");
            _mode = LexerMode.Normal;
            return Token.CreateLiteral(TokenType.InterpStringUnterminated, "", CreateSpan(CurrentPosition), "");
        }

        var start = CurrentPosition;
        var ch = CurrentChar;

        // Handle braces specially to track depth
        if (ch == '{')
        {
            _braceDepth++;
            Advance();
            return new Token(TokenType.LeftBrace, "{", CreateSpan(start));
        }

        if (ch == '}')
        {
            if (_braceDepth > 0)
            {
                // Nested brace, decrement depth
                _braceDepth--;
                Advance();
                return new Token(TokenType.RightBrace, "}", CreateSpan(start));
            }
            else
            {
                // Closing brace at depth 0 - end of interpolation
                Advance();
                _mode = LexerMode.InterpolatedString;
                return new Token(TokenType.RightBrace, "}", CreateSpan(start));
            }
        }

        // Special handling for quotes when no delimiters are open
        // If we see " and there are no open ( [ or {, it's likely the user forgot the closing }
        // If there ARE open delimiters, it's probably a nested string like Func("arg") or arr["key"]
        if (ch == '"' && _braceDepth == 0 && _parenDepth == 0 && _bracketDepth == 0)
        {
            // User likely forgot the closing } before the closing quote of the interpolated string
            AddError("Unexpected quote in interpolation expression - missing '}' before closing quote");
            Advance(); // Consume the quote
            _mode = LexerMode.Normal;
            return Token.CreateLiteral(TokenType.InterpStringUnterminated, "\"", CreateSpan(start), "");
        }

        // For all other tokens, use normal lexing logic
        // Collect leading trivia first
        var leadingTrivia = new List<Token>();

        while (!IsAtEnd)
        {
            if (char.IsWhiteSpace(CurrentChar))
            {
                leadingTrivia.Add(ScanWhitespace());
            }
            else if (CurrentChar == '/' && PeekChar() == '*')
            {
                leadingTrivia.Add(ScanBlockComment());
            }
            else if (CurrentChar == '<' && PeekChar() == '*')
            {
                leadingTrivia.Add(ScanNestedComment());
            }
            else if (IsRemComment())
            {
                leadingTrivia.Add(ScanRemComment());
            }
            else
            {
                break; // Found non-trivia token
            }
        }

        // Check for EOL after trivia
        if (CurrentChar == '\n' || CurrentChar == '\r')
        {
            AddError("Unterminated interpolation expression");
            _mode = LexerMode.Normal;
            return Token.CreateLiteral(TokenType.InterpStringUnterminated, "", CreateSpan(CurrentPosition), "");
        }

        if (IsAtEnd)
        {
            AddError("Unterminated interpolation expression");
            _mode = LexerMode.Normal;
            return null;
        }

        // Re-check character after consuming trivia
        start = CurrentPosition;
        ch = CurrentChar;

        // Handle braces again (in case we consumed trivia)
        if (ch == '{')
        {
            _braceDepth++;
            Advance();
            var token = new Token(TokenType.LeftBrace, "{", CreateSpan(start));
            foreach (var trivia in leadingTrivia)
            {
                token.AddLeadingTrivia(trivia);
            }
            return token;
        }

        if (ch == '}')
        {
            Token token;
            if (_braceDepth > 0)
            {
                _braceDepth--;
                Advance();
                token = new Token(TokenType.RightBrace, "}", CreateSpan(start));
            }
            else
            {
                Advance();
                _mode = LexerMode.InterpolatedString;
                token = new Token(TokenType.RightBrace, "}", CreateSpan(start));
            }
            foreach (var trivia in leadingTrivia)
            {
                token.AddLeadingTrivia(trivia);
            }
            return token;
        }

        // Use normal token scanning logic
        Token? normalToken = ch switch
        {
            // Special operators
            '/' when PeekChar() == '+' => ScanSlashPlus(),

            // Operators and punctuation
            // '+/' followed by '*' is '+' then a block comment, not the annotation-close operator
            '+' when PeekChar() == '/' && PeekChar(2) != '*' => ScanPlusSlash(),
            '+' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.PlusEqual),
            '+' => ScanSingleCharOperator(TokenType.Plus),

            '-' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.MinusEqual),
            '-' => ScanSingleCharOperator(TokenType.Minus),

            '*' when PeekChar() == '*' => ScanTwoCharOperator(TokenType.Power),
            '*' => ScanSingleCharOperator(TokenType.Star),

            '/' => ScanSingleCharOperator(TokenType.Div),

            '=' => ScanSingleCharOperator(TokenType.Equal),

            '<' when PeekChar() == '>' => ScanTwoCharOperator(TokenType.NotEqual),
            '<' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.LessThanOrEqual),
            '<' => ScanSingleCharOperator(TokenType.LessThan),

            '>' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.GreaterThanOrEqual),
            '>' => ScanSingleCharOperator(TokenType.GreaterThan),

            '!' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.NotEqual),

            '|' when PeekChar() == '|' => ScanTwoCharOperator(TokenType.DirectiveOr),
            '|' when PeekChar() == '=' => ScanTwoCharOperator(TokenType.PipeEqual),
            '|' => ScanSingleCharOperator(TokenType.Pipe),

            '(' => ScanSingleCharOperator(TokenType.LeftParen),
            ')' => ScanSingleCharOperator(TokenType.RightParen),
            '[' => ScanSingleCharOperator(TokenType.LeftBracket),
            ']' => ScanSingleCharOperator(TokenType.RightBracket),
            ';' => ScanSingleCharOperator(TokenType.Semicolon),
            ',' => ScanSingleCharOperator(TokenType.Comma),
            '.' => ScanSingleCharOperator(TokenType.Dot),
            ':' => ScanSingleCharOperator(TokenType.Colon),
            '@' => ScanSingleCharOperator(TokenType.At),

            // String literals (nested strings in interpolation)
            '"' => ScanStringLiteral('"'),
            '\'' => ScanStringLiteral('\''),

            // Numbers
            _ when char.IsDigit(ch) => ScanNumber(),

            // Identifiers, keywords, and variables
            '&' when PeekChar() == '&' => ScanTwoCharOperator(TokenType.DirectiveAnd),
            '&' => ScanUserVariable(),
            '%' => ScanSystemIdentifier(),
            '#' when IsDirectiveStart() => ScanDirective(),
            '^' => ScanSingleCharOperator(TokenType.Caret),

            // Note: No interpolated string handling here - we're inside an interpolation
            // Letters and identifiers
            _ when char.IsLetter(ch) || ch == '_' || ch == '$' || ch == '#' => ScanIdentifierOrKeyword(),

            _ => ScanInvalidCharacter()
        };

        // Attach leading trivia
        if (normalToken != null)
        {
            foreach (var trivia in leadingTrivia)
            {
                normalToken.AddLeadingTrivia(trivia);
            }

            // Track depth for parentheses and brackets to detect nested strings
            switch (normalToken.Type)
            {
                case TokenType.LeftParen:
                    _parenDepth++;
                    break;
                case TokenType.RightParen:
                    if (_parenDepth > 0) _parenDepth--;
                    break;
                case TokenType.LeftBracket:
                    _bracketDepth++;
                    break;
                case TokenType.RightBracket:
                    if (_bracketDepth > 0) _bracketDepth--;
                    break;
            }
        }

        return normalToken;
    }

    private Token ScanNumber()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();
        var hasDecimal = false;

        // Handle negative numbers
        if (CurrentChar == '-')
        {
            sb.Append(Advance());
        }

        while (!IsAtEnd && char.IsDigit(CurrentChar))
        {
            sb.Append(Advance());
        }

        // Check for decimal point
        if (!IsAtEnd && CurrentChar == '.' && char.IsDigit(PeekChar()))
        {
            hasDecimal = true;
            sb.Append(Advance()); // '.'

            while (!IsAtEnd && char.IsDigit(CurrentChar))
            {
                sb.Append(Advance());
            }
        }

        var text = sb.ToString();
        object value;
        TokenType tokenType;

        // PeopleCode numbers are arbitrary-precision: widen on overflow and fall back
        // to the raw source text rather than corrupting the value (previously became 0)
        if (hasDecimal)
        {
            tokenType = TokenType.DecimalLiteral;
            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue))
                value = decimalValue;
            else
                value = text;
        }
        else
        {
            tokenType = TokenType.IntegerLiteral;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                value = intValue;
            else if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
                value = longValue;
            else if (decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decValue))
                value = decValue;
            else
                value = text;
        }

        return Token.CreateLiteral(tokenType, text, CreateSpan(start), value);
    }

    private Token ScanUserVariable()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        Advance(); // '&'
        sb.Append('&');

        while (!IsAtEnd && IsIdentifierChar(CurrentChar))
        {
            sb.Append(Advance());
        }

        return Token.CreateIdentifier(TokenType.UserVariable, sb.ToString(), CreateSpan(start));
    }

    private Token ScanSystemIdentifier()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        Advance(); // '%'
        sb.Append('%');

        // Special case for %SUPER (only if followed by word boundary)
        if (MatchText("SUPER") && IsWordBoundaryForSpecialKeyword(5))
        {
            sb.Append("SUPER");
            for (int i = 0; i < 5; i++) Advance();
            return Token.CreateKeyword(TokenType.Super, sb.ToString(), CreateSpan(start));
        }

        // Special case for %METADATA (only if followed by word boundary)
        if (MatchText("METADATA") && IsWordBoundaryForSpecialKeyword(8))
        {
            sb.Append("METADATA");
            for (int i = 0; i < 8; i++) Advance();
            return Token.CreateIdentifier(TokenType.Metadata, sb.ToString(), CreateSpan(start));
        }

        // Scan the rest of the identifier
        while (!IsAtEnd && IsIdentifierChar(CurrentChar))
        {
            sb.Append(Advance());
        }

        var text = sb.ToString();

        // Check if it's a known system variable
        if (SystemVariables.Contains(text))
        {
            return Token.CreateIdentifier(TokenType.SystemVariable, text, CreateSpan(start));
        }

        // Otherwise, it's a system constant
        return Token.CreateIdentifier(TokenType.SystemConstant, text, CreateSpan(start));
    }

    private Token ScanDirective()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        Advance(); // '#'
        sb.Append('#');

        // Scan the directive keyword
        while (!IsAtEnd && (char.IsLetter(CurrentChar) || CurrentChar == '-'))
        {
            sb.Append(Advance());
        }

        var directive = sb.ToString().ToUpperInvariant();
        var tokenType = directive switch
        {
            "#IF" => TokenType.DirectiveIf,
            "#ELSE" => TokenType.DirectiveElse,
            "#END-IF" => TokenType.DirectiveEndIf,
            "#THEN" => TokenType.DirectiveThen,
            "#TOOLSREL" => TokenType.DirectiveToolsRel,
            _ => TokenType.DirectiveAtom
        };

        return Token.CreateTrivia(tokenType, sb.ToString(), CreateSpan(start));
    }

    private Token ScanIdentifierOrKeyword()
    {
        var start = CurrentPosition;
        var sb = new StringBuilder();

        while (!IsAtEnd && IsIdentifierChar(CurrentChar))
        {
            sb.Append(Advance());
        }

        var text = sb.ToString();

        // Check for multi-word keywords like "END-CLASS"
        if (text.ToUpperInvariant() == "END" && !IsAtEnd && (CurrentChar == ' ' || CurrentChar == '-'))
        {
            // Look ahead for END keywords
            var endKeyword = ScanEndKeyword(sb, start);
            if (endKeyword != null) return endKeyword;
        }

        // Check for WHEN-OTHER pattern
        if (text.ToUpperInvariant() == "WHEN" && !IsAtEnd && CurrentChar == '-')
        {
            // Look ahead for WHEN-OTHER keyword
            var whenKeyword = ScanWhenKeyword(sb, start);
            if (whenKeyword != null) return whenKeyword;
        }

        // Check for boolean literals first (before keywords)
        if (text.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
        {
            return Token.CreateLiteral(TokenType.BooleanLiteral, text, CreateSpan(start), true);
        }
        if (text.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
        {
            return Token.CreateLiteral(TokenType.BooleanLiteral, text, CreateSpan(start), false);
        }

        // Check if it's a record event
        if (RecordEvents.Contains(text))
        {
            return Token.CreateIdentifier(TokenType.RecordEvent, text, CreateSpan(start));
        }

        // Check if it's a keyword
        if (Keywords.TryGetValue(text, out var keywordType))
        {
            return Token.CreateKeyword(keywordType, text, CreateSpan(start));
        }

        // It's a generic identifier
        return Token.CreateIdentifier(TokenType.GenericId, text, CreateSpan(start));
    }

    private Token? ScanEndKeyword(StringBuilder sb, SourcePosition start)
    {
        var savedPosition = _position;
        var savedLine = _line;
        var savedColumn = _column;
        var savedLength = sb.Length;

        // Strict form only: END-<keyword> with a single hyphen and no spaces —
        // "End Class" / "End - Class" are not valid END keywords
        if (IsAtEnd || CurrentChar != '-')
        {
            return null;
        }
        sb.Append(Advance()); // '-'

        while (!IsAtEnd && char.IsLetter(CurrentChar))
        {
            sb.Append(Advance());
        }

        var fullKeyword = sb.ToString().ToUpperInvariant();

        if (Keywords.TryGetValue(fullKeyword, out var keywordType))
        {
            return Token.CreateKeyword(keywordType, sb.ToString(), CreateSpan(start));
        }

        // Not a recognized END keyword, backtrack
        _position = savedPosition;
        _line = savedLine;
        _column = savedColumn;
        sb.Length = savedLength;
        return null;
    }

    private Token? ScanWhenKeyword(StringBuilder sb, SourcePosition start)
    {
        var savedPosition = _position;
        var savedLine = _line;
        var savedColumn = _column;

        // Skip hyphens (should be exactly one for WHEN-OTHER)
        if (!IsAtEnd && CurrentChar == '-')
        {
            sb.Append(Advance());
        }

        // Scan the next word
        var secondWord = new StringBuilder();
        while (!IsAtEnd && char.IsLetter(CurrentChar))
        {
            var ch = Advance();
            sb.Append(ch);
            secondWord.Append(ch);
        }

        var fullKeyword = sb.ToString().Replace(" ", "-").ToUpperInvariant();

        if (Keywords.TryGetValue(fullKeyword, out var keywordType))
        {
            return Token.CreateKeyword(keywordType, sb.ToString(), CreateSpan(start));
        }

        // Not a recognized WHEN keyword, backtrack
        _position = savedPosition;
        _line = savedLine;
        _column = savedColumn;
        return null;
    }

    private Token ScanInvalidCharacter()
    {
        var start = CurrentPosition;
        var text = Advance().ToString();
        // Consume the full code point: a surrogate pair is one character, not two
        if (char.IsHighSurrogate(text[0]) && !IsAtEnd && char.IsLowSurrogate(CurrentChar))
        {
            text += Advance();
        }
        AddError($"Invalid character: '{text}'");
        return new Token(TokenType.Invalid, text, CreateSpan(start));
    }

    private bool IsIdentifierChar(char ch)
    {
        return char.IsLetterOrDigit(ch) || ch == '_' || ch == '#' || ch == '$' || ch == '@';
    }

    /// <summary>
    /// Check if the character at the given offset from current position represents a word boundary
    /// for special keywords like %SUPER and %METADATA. Returns true if:
    /// - At end of input
    /// - Next character is a dot (.) for app class paths like %Metadata.ApplicationPackage
    /// - Next character is not an identifier character (whitespace, operator, etc.)
    /// Returns false if next character is an identifier character, indicating a longer identifier.
    /// </summary>
    private bool IsWordBoundaryForSpecialKeyword(int offset)
    {
        var peekPos = _position + offset;

        // At end of input - valid boundary
        if (peekPos >= _source.Length)
            return true;

        var nextChar = _source[peekPos];

        // Dot indicates app class path usage like %Metadata.ApplicationPackage - valid boundary
        if (nextChar == '.')
            return true;

        // If next character is an identifier character, it's part of a longer identifier
        // Examples: %MetaDataChange_Success, %SuperUserRole
        if (IsIdentifierChar(nextChar))
            return false;

        // Any other character (whitespace, operator, etc.) is a valid boundary
        return true;
    }

    private bool IsDirectiveStart()
    {
        if (CurrentChar != '#') return false;

        // Check for known directive patterns
        if (MatchText("#IF")) return true;
        if (MatchText("#ELSE")) return true;
        if (MatchText("#THEN")) return true;
        if (MatchText("#END-IF")) return true;
        if (MatchText("#TOOLSREL")) return true;

        return false;
    }

    private bool MatchText(string text)
    {
        if (_position + text.Length > _source.Length)
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (char.ToUpperInvariant(_source[_position + i]) != char.ToUpperInvariant(text[i]))
                return false;
        }

        return true;
    }
}

/// <summary>
/// Represents a lexical error
/// </summary>
public class LexError
{
    public string Message { get; }
    public SourcePosition Position { get; }

    public LexError(string message, SourcePosition position)
    {
        Message = message;
        Position = position;
    }

    public override string ToString()
    {
        return $"{Position}: {Message}";
    }
}

/// <summary>
/// Lexer modes for handling interpolated strings
/// </summary>
internal enum LexerMode
{
    /// <summary>
    /// Normal lexing mode
    /// </summary>
    Normal,

    /// <summary>
    /// Inside interpolated string, scanning string content
    /// </summary>
    InterpolatedString,

    /// <summary>
    /// Inside interpolation expression (between { and })
    /// </summary>
    InterpolationExpression
}