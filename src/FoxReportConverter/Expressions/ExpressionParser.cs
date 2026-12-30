using System.Globalization;
using System.Text.RegularExpressions;

namespace FoxReportConverter.Expressions;

/// <summary>Recursive descent parser for the expressions that occur in FoxPro reports.</summary>
public sealed partial class ExpressionParser
{
    private enum Kind { End, String, Number, Date, Name, Dotted, Operator }
    private sealed record Token(Kind Kind, string Text, int Start, int End);

    private readonly string _source;
    private int _position;
    private int _lastEnd;
    private Token _current;
    private int _depth;

    private ExpressionParser(string source) { _source = source; _current = Next(afterOperand: false); }

    public static Expr Parse(string source)
    {
        var parser = new ExpressionParser(source);
        var result = parser.ParseOr();
        if (parser._current.Kind != Kind.End) throw parser.Unexpected();
        return result;
    }

    public static Expr? TryParse(string source)
    {
        try { return Parse(source); }
        catch (ExpressionException) { return null; }
    }

    private ExpressionException Unexpected() =>
        new(_current.Kind == Kind.End ? "unexpected end of expression" : $"unexpected '{_current.Text}' at position {_current.Start + 1}");

    // ---- Tokens ----

    // '[' starts a string where an operand is expected, but an array index after a name.
    private Token Next(bool afterOperand)
    {
        while (_position < _source.Length && (char.IsWhiteSpace(_source[_position]) || _source[_position] is ';' or '\0')) _position++;
        var start = _position;
        if (start >= _source.Length || _source.AsSpan(start).StartsWith("&&")) return new Token(Kind.End, "", start, start);
        var c = _source[start];

        if (c is '"' or '\'' || c == '[' && !afterOperand)
        {
            var end = _source.IndexOf(c == '[' ? ']' : c, start + 1);
            if (end < 0) throw new ExpressionException("unterminated string");
            return Take(Kind.String, end + 1, _source[(start + 1)..end]);
        }
        if (c == '{')
        {
            var end = _source.IndexOf('}', start);
            if (end < 0) throw new ExpressionException("unterminated date");
            return Take(Kind.Date, end + 1, _source[(start + 1)..end]);
        }
        if (c == '.' && DottedWord().Match(_source, start) is { Success: true } word && word.Index == start)
            return Take(Kind.Dotted, start + word.Length, word.Groups[1].Value.ToUpperInvariant());
        if (char.IsAsciiDigit(c) || c == '.' && start + 1 < _source.Length && char.IsAsciiDigit(_source[start + 1]))
        {
            var match = NumberPattern().Match(_source, start);
            return Take(Kind.Number, start + match.Length, match.Value);
        }
        if (char.IsLetter(c) || c == '_')
        {
            var end = start;
            while (end < _source.Length && (char.IsLetterOrDigit(_source[end]) || _source[end] == '_')) end++;
            return Take(Kind.Name, end, _source[start..end]);
        }
        foreach (var op in (string[])["**", "==", "<>", "!=", "<=", ">=", "=<", "=>", "->"])
            if (string.CompareOrdinal(_source, start, op, 0, 2) == 0) return Take(Kind.Operator, start + 2, op);
        return Take(Kind.Operator, start + 1, c.ToString());

        Token Take(Kind kind, int end, string text) { _position = end; return new Token(kind, text, start, end); }
    }

    private Token Advance(bool afterOperand = false)
    {
        var token = _current;
        _lastEnd = token.End;
        _current = Next(afterOperand);
        return token;
    }

    private bool IsOperator(params ReadOnlySpan<string> operators) => _current.Kind == Kind.Operator && operators.Contains(_current.Text);
    private bool IsWord(string word) => _current.Kind is Kind.Name or Kind.Dotted && _current.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private void Expect(string op, bool afterOperand)
    {
        if (!IsOperator(op)) throw Unexpected();
        Advance(afterOperand);
    }

    // ---- Grammar, lowest precedence first ----

    private Binary Combine(string op, Expr left, Expr right) => new(op, left, right) { Start = left.Start, End = _lastEnd };

    private Expr ParseOr()
    {
        if (++_depth > 200) throw new ExpressionException("nested too deeply");
        var left = ParseAnd();
        while (IsWord("OR")) { Advance(); left = Combine("OR", left, ParseAnd()); }
        _depth--;
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (IsWord("AND")) { Advance(); left = Combine("AND", left, ParseNot()); }
        return left;
    }

    private Expr ParseNot()
    {
        var negations = new Stack<int>();
        while (IsWord("NOT") || IsOperator("!")) negations.Push(Advance().Start);
        var operand = ParseComparison();
        while (negations.TryPop(out var start)) operand = new Unary("NOT", operand) { Start = start, End = _lastEnd };
        return operand;
    }

    private Expr ParseComparison()
    {
        var left = ParseSum();
        while (IsOperator("=", "==", "<>", "!=", "#", "<", ">", "<=", ">=", "=<", "=>", "$"))
        {
            var op = Advance().Text switch { "!=" or "#" => "<>", "=<" => "<=", "=>" => ">=", var other => other };
            // "a = !b" is legal
            var right = IsOperator("!") || IsWord("NOT") ? ParseNot() : ParseSum();
            left = Combine(op, left, right);
        }
        return left;
    }

    private Expr ParseSum()
    {
        var left = ParseProduct();
        while (IsOperator("+", "-")) { var op = Advance().Text; left = Combine(op, left, ParseProduct()); }
        return left;
    }

    private Expr ParseProduct()
    {
        var left = ParsePower();
        while (IsOperator("*", "/", "%")) { var op = Advance().Text; left = Combine(op, left, ParsePower()); }
        return left;
    }

    private Expr ParsePower()
    {
        var left = ParseUnary();
        while (IsOperator("^", "**")) { Advance(); left = Combine("^", left, ParseUnary()); }
        return left;
    }

    private Expr ParseUnary()
    {
        var signs = new Stack<Token>();
        while (IsOperator("-", "+")) signs.Push(Advance());
        var operand = ParsePrimary();
        while (signs.TryPop(out var sign))
            if (sign.Text == "-") operand = new Unary("-", operand) { Start = sign.Start, End = _lastEnd };
        return operand;
    }

    private Expr ParsePrimary()
    {
        var start = _current.Start;
        switch (_current.Kind)
        {
            case Kind.String:
                return new StringLiteral(Advance(true).Text) { Start = start, End = _lastEnd };
            case Kind.Number:
                if (!decimal.TryParse(_current.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) throw Unexpected();
                Advance(true);
                return new NumberLiteral(number) { Start = start, End = _lastEnd };
            case Kind.Date:
                var date = ParseDate(_current.Text);
                Advance(true);
                return new DateLiteral(date) { Start = start, End = _lastEnd };
            case Kind.Dotted when _current.Text is "T" or "Y" or "F" or "N":
                return new BoolLiteral(Advance(true).Text is "T" or "Y") { Start = start, End = _lastEnd };
            case Kind.Dotted when _current.Text == "NULL":
                Advance(true);
                return new NullLiteral { Start = start, End = _lastEnd };
            case Kind.Name:
                return ParseName(start);
            case Kind.Operator when _current.Text == "(":
                Advance();
                var inner = ParseOr();
                Expect(")", afterOperand: true);
                return inner with { Start = start, End = _lastEnd };
            default:
                throw Unexpected();
        }
    }

    private Expr ParseName(int start)
    {
        var parts = new List<string> { Advance(true).Text };
        Expr? result = null;
        while (true)
        {
            // "a.b" and the older "a->b". Next() reads ".and." as one token, so "a.and.b" is unaffected.
            if (IsOperator(".", "->"))
            {
                Advance(true);
                if (_current.Kind != Kind.Name) throw Unexpected();
                parts.Add(Advance(true).Text);
                result = null;
            }
            else if (IsOperator("(", "["))
            {
                var close = _current.Text == "(" ? ")" : "]";
                Advance();
                var arguments = new List<Expr>();
                if (!IsOperator(close))
                {
                    arguments.Add(ParseOr());
                    while (IsOperator(",")) { Advance(); arguments.Add(ParseOr()); }
                }
                Expect(close, afterOperand: true);
                result = new Call([.. parts], arguments) { Start = start, End = _lastEnd };
            }
            else break;
        }
        return result ?? new NameRef(parts) { Start = start, End = _lastEnd };
    }

    private static DateTime? ParseDate(string text)
    {
        text = text.Trim();
        if (text.Trim('^', '/', '-', '.', ':', ',', ' ').Length == 0) return null;
        // Only the strict form is unambiguous; others depend on SET DATE.
        if (!text.StartsWith('^')) throw new ExpressionException($"the date {{{text}}} depends on SET DATE");
        if (!DateTime.TryParse(text[1..].Replace(',', ' '), CultureInfo.InvariantCulture, out var value)) throw new ExpressionException($"invalid date {{{text}}}");
        return value;
    }

    [GeneratedRegex(@"\G\.(AND|OR|NOT|NULL|T|F|Y|N)\.", RegexOptions.IgnoreCase)] private static partial Regex DottedWord();
    [GeneratedRegex(@"\G(\d+(\.(?![A-Z])\d*)?|\.\d+)(E[+-]?\d+)?", RegexOptions.IgnoreCase)] private static partial Regex NumberPattern();
}
