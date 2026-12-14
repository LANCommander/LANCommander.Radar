using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// Evaluates the SQL-like filters SB clients send, e.g.
/// <c>numplayers&gt;0 and gamever='1.6' and hostname like '%clan%'</c>.
/// Supports <c>= == != &lt;&gt; &lt; &gt; &lt;= &gt;=</c>, <c>like</c>/<c>not like</c> with <c>%</c>/<c>_</c>,
/// <c>is null</c>/<c>is not null</c>, <c>and or not &amp;&amp; || !</c>, parentheses and <c>+ - * /</c>.
/// </summary>
public sealed class SbFilter
{
    private readonly Node _root;

    private SbFilter(Node root) => _root = root;

    /// <summary>A filter that matches every server.</summary>
    public static readonly SbFilter All = new(new Literal(Value.FromNumber(1)));

    /// <summary>
    /// Parses a filter. Returns false for syntax this evaluator doesn't understand; callers should
    /// then fall back to <see cref="All"/>, since showing too many servers beats showing none.
    /// </summary>
    public static bool TryParse(string? text, out SbFilter filter)
    {
        filter = All;

        if (string.IsNullOrWhiteSpace(text))
            return true;

        try
        {
            var parser = new Parser(Tokenize(text));
            var root = parser.ParseExpression();

            if (!parser.AtEnd)
                return false;

            filter = new SbFilter(root);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public bool Matches(IReadOnlyDictionary<string, string> properties) => _root.Evaluate(properties).IsTruthy;

    #region Values

    private readonly record struct Value(string Text, double? Number)
    {
        public static Value FromNumber(double number) => new(number.ToString(CultureInfo.InvariantCulture), number);

        public static Value FromText(string text) =>
            new(text, double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null);

        public bool IsTruthy => Number is { } n ? n != 0 : Text.Length > 0;

        public static int Compare(Value a, Value b) =>
            a.Number is { } x && b.Number is { } y
                ? x.CompareTo(y)
                : string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region AST

    private abstract record Node
    {
        public abstract Value Evaluate(IReadOnlyDictionary<string, string> p);
    }

    private sealed record Literal(Value Value) : Node
    {
        public override Value Evaluate(IReadOnlyDictionary<string, string> p) => Value;
    }

    private sealed record Variable(string Name) : Node
    {
        // Missing keys read as empty, so "numplayers>0" excludes servers that never reported it.
        public override Value Evaluate(IReadOnlyDictionary<string, string> p) =>
            Value.FromText(p.TryGetValue(Name, out var v) ? v : "");
    }

    private sealed record Not(Node Operand) : Node
    {
        public override Value Evaluate(IReadOnlyDictionary<string, string> p) => Bool(!Operand.Evaluate(p).IsTruthy);
    }

    /// <summary><c>x is null</c>: a key the server never reported, or reported empty.</summary>
    private sealed record IsEmpty(Node Operand) : Node
    {
        public override Value Evaluate(IReadOnlyDictionary<string, string> p) => Bool(Operand.Evaluate(p).Text.Length == 0);
    }

    private sealed record Binary(string Op, Node Left, Node Right) : Node
    {
        public override Value Evaluate(IReadOnlyDictionary<string, string> p)
        {
            switch (Op)
            {
                case "and": return Bool(Left.Evaluate(p).IsTruthy && Right.Evaluate(p).IsTruthy);
                case "or": return Bool(Left.Evaluate(p).IsTruthy || Right.Evaluate(p).IsTruthy);
            }

            var l = Left.Evaluate(p);
            var r = Right.Evaluate(p);

            return Op switch
            {
                "=" => Bool(Value.Compare(l, r) == 0),
                "!=" => Bool(Value.Compare(l, r) != 0),
                "<" => Bool(Value.Compare(l, r) < 0),
                ">" => Bool(Value.Compare(l, r) > 0),
                "<=" => Bool(Value.Compare(l, r) <= 0),
                ">=" => Bool(Value.Compare(l, r) >= 0),
                "like" => Bool(Like(l.Text, r.Text)),
                "not like" => Bool(!Like(l.Text, r.Text)),
                "+" => Value.FromNumber((l.Number ?? 0) + (r.Number ?? 0)),
                "-" => Value.FromNumber((l.Number ?? 0) - (r.Number ?? 0)),
                "*" => Value.FromNumber((l.Number ?? 0) * (r.Number ?? 0)),
                "/" => Value.FromNumber(r.Number is null or 0 ? 0 : (l.Number ?? 0) / r.Number.Value),
                _ => throw new InvalidOperationException(Op),
            };
        }
    }

    private static Value Bool(bool b) => Value.FromNumber(b ? 1 : 0);

    private static bool Like(string text, string pattern)
    {
        var regex = new StringBuilder("^");

        foreach (var c in pattern)
        {
            regex.Append(c switch
            {
                '%' => ".*",
                '_' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }

        regex.Append('$');

        try
        {
            return Regex.IsMatch(text, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(50));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    #endregion

    #region Parsing

    private enum TokenKind { Identifier, Number, String, Operator }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '\'' or '"')
            {
                var end = text.IndexOf(c, i + 1);

                if (end < 0)
                    throw new FormatException("Unterminated string");

                tokens.Add(new Token(TokenKind.String, text[(i + 1)..end]));
                i = end + 1;
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                var start = i;

                while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.'))
                    i++;

                tokens.Add(new Token(TokenKind.Number, text[start..i]));
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var start = i;

                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;

                tokens.Add(new Token(TokenKind.Identifier, text[start..i]));
            }
            else
            {
                var two = i + 1 < text.Length ? text.Substring(i, 2) : "";

                if (two is "==" or "!=" or "<>" or "<=" or ">=" or "&&" or "||")
                {
                    tokens.Add(new Token(TokenKind.Operator, two));
                    i += 2;
                }
                else if ("=<>!()+-*/".Contains(c))
                {
                    tokens.Add(new Token(TokenKind.Operator, c.ToString()));
                    i++;
                }
                else
                {
                    throw new FormatException($"Unexpected '{c}'");
                }
            }
        }

        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _position;

        public bool AtEnd => _position >= tokens.Count;

        private Token? Peek(int offset = 0) => _position + offset < tokens.Count ? tokens[_position + offset] : null;

        private bool IsKeyword(Token? token, string keyword) =>
            token is { Kind: TokenKind.Identifier } t && t.Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);

        private bool IsOperator(Token? token, params string[] ops) =>
            token is { Kind: TokenKind.Operator } t && ops.Contains(t.Text);

        public Node ParseExpression() => ParseOr();

        private Node ParseOr()
        {
            var left = ParseAnd();

            while (IsKeyword(Peek(), "or") || IsOperator(Peek(), "||"))
            {
                _position++;
                left = new Binary("or", left, ParseAnd());
            }

            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();

            while (IsKeyword(Peek(), "and") || IsOperator(Peek(), "&&"))
            {
                _position++;
                left = new Binary("and", left, ParseNot());
            }

            return left;
        }

        private Node ParseNot()
        {
            if (IsKeyword(Peek(), "not") || IsOperator(Peek(), "!"))
            {
                _position++;
                return new Not(ParseNot());
            }

            return ParseComparison();
        }

        private Node ParseComparison()
        {
            var left = ParseAdditive();
            var token = Peek();

            if (IsOperator(token, "=", "==", "!=", "<>", "<", ">", "<=", ">="))
            {
                _position++;
                var op = token!.Value.Text switch { "==" => "=", "<>" => "!=", var o => o };
                return new Binary(op, left, ParseAdditive());
            }

            if (IsKeyword(token, "like"))
            {
                _position++;
                return new Binary("like", left, ParseAdditive());
            }

            if (IsKeyword(token, "not") && IsKeyword(Peek(1), "like"))
            {
                _position += 2;
                return new Binary("not like", left, ParseAdditive());
            }

            // "groupid is null": the Peer SDK lists games outside any group room this way.
            if (IsKeyword(token, "is"))
            {
                var negated = IsKeyword(Peek(1), "not");
                _position += negated ? 2 : 1;

                if (!IsKeyword(Peek(), "null"))
                    throw new FormatException("Expected null after is");

                _position++;
                Node isNull = new IsEmpty(left);
                return negated ? new Not(isNull) : isNull;
            }

            return left;
        }

        private Node ParseAdditive()
        {
            var left = ParseMultiplicative();

            while (IsOperator(Peek(), "+", "-"))
            {
                var op = tokens[_position++].Text;
                left = new Binary(op, left, ParseMultiplicative());
            }

            return left;
        }

        private Node ParseMultiplicative()
        {
            var left = ParsePrimary();

            while (IsOperator(Peek(), "*", "/"))
            {
                var op = tokens[_position++].Text;
                left = new Binary(op, left, ParsePrimary());
            }

            return left;
        }

        private Node ParsePrimary()
        {
            var token = Peek() ?? throw new FormatException("Unexpected end of filter");
            _position++;

            switch (token.Kind)
            {
                case TokenKind.Number:
                    return new Literal(Value.FromText(token.Text));
                case TokenKind.String:
                    return new Literal(Value.FromText(token.Text));
                case TokenKind.Identifier:
                    return new Variable(token.Text);
                case TokenKind.Operator when token.Text == "(":
                    var inner = ParseExpression();

                    if (!IsOperator(Peek(), ")"))
                        throw new FormatException("Missing )");

                    _position++;
                    return inner;
                case TokenKind.Operator when token.Text == "-":
                    return new Binary("-", new Literal(Value.FromNumber(0)), ParsePrimary());
                default:
                    throw new FormatException($"Unexpected '{token.Text}'");
            }
        }
    }

    #endregion
}
