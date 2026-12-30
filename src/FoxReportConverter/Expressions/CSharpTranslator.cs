using FoxReportConverter.Model;
using System.Globalization;
using System.Text;

namespace FoxReportConverter.Expressions;

/// <summary>
/// Translates FoxPro expressions to the C# dialect of FastReport, where data is written as <c>[Table.Column]</c>.
/// FoxPro is dynamically typed, so column types are first inferred from the way each column is used:
/// call <see cref="Learn"/> for every expression, then <see cref="Translate"/>.
/// </summary>
internal sealed class CSharpTranslator(Report report, string mainSource)
{
    public sealed class Symbol(string name) { public string Name => name; public ValueType Type { get; set; } }

    private readonly Dictionary<string, Dictionary<string, Symbol>> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Symbol> _parameters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Symbol> _stubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _helpers = [];
    private readonly HashSet<Symbol> _calledStubs = [];
    private readonly Stack<string> _variablesInProgress = new();

    /// <summary>Data sources by alias, with the columns the report uses.</summary>
    public IReadOnlyDictionary<string, Dictionary<string, Symbol>> Sources => _sources;
    /// <summary>Memory variables and form properties, which become report parameters.</summary>
    public IEnumerable<Symbol> Parameters => _parameters.Values;
    /// <summary>User-defined functions without a known equivalent.</summary>
    public IEnumerable<Symbol> Stubs => _stubs.Values.Where(_calledStubs.Contains);
    public IEnumerable<string> HelperCode => FoxFunctions.CollectCode(_helpers);

    public static string TotalName(ReportVariable variable) => "Var_" + variable.Name;

    // ---- Names ----

    private static bool IsPageVariable(string name) => name.ToUpperInvariant() is "_PAGENO" or "_PAGETOTAL";

    private ReportVariable? FindVariable(NameRef name)
    {
        var bare = name.Parts.Count == 2 && name.Parts[0].Equals("m", StringComparison.OrdinalIgnoreCase) ? name.Parts[1] : name.Parts.Count == 1 ? name.Parts[0] : null;
        return bare is null ? null : report.Variables.FirstOrDefault(v => v.Name.Equals(bare, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for memory variables and object properties, i.e. everything that is not alias.field or a bare field.</summary>
    private static bool IsParameter(NameRef name) =>
        name.Parts.Count > 2 || name.Parts[0].StartsWith('_') ||
        name.Parts.Count == 2 && name.Parts[0].ToUpperInvariant() is "M" or "THISFORM" or "THIS" or "THISFORMSET";

    private (Symbol Symbol, string Code) Resolve(NameRef name)
    {
        if (IsParameter(name))
        {
            var parameter = GetOrAdd(_parameters, string.Join('_', name.Parts[0].Equals("m", StringComparison.OrdinalIgnoreCase) ? name.Parts.Skip(1) : name.Parts));
            return (parameter, $"[{parameter.Name}]");
        }
        var alias = name.Parts.Count == 2 ? name.Parts[0] : mainSource;
        if (!_sources.TryGetValue(alias, out var columns)) _sources[alias] = columns = new(StringComparer.OrdinalIgnoreCase);
        var column = GetOrAdd(columns, name.Parts[^1]);
        var source = _sources.Keys.First(k => k.Equals(alias, StringComparison.OrdinalIgnoreCase));
        return (column, $"[{source}.{column.Name}]");
    }

    private static Symbol GetOrAdd(Dictionary<string, Symbol> symbols, string name)
    {
        if (!symbols.TryGetValue(name, out var symbol)) symbols[name] = symbol = new Symbol(name);
        return symbol;
    }

    private Symbol Stub(Call call) => GetOrAdd(_stubs, "Fox_" + string.Join('_', call.Name));

    // ---- Type inference ----

    private static ValueType First(params ReadOnlySpan<ValueType> types)
    {
        foreach (var type in types) if (type != ValueType.Unknown) return type;
        return ValueType.Unknown;
    }

    private ValueType TypeOf(Expr node)
    {
        switch (node)
        {
            case StringLiteral: return ValueType.Text;
            case NumberLiteral: return ValueType.Number;
            case BoolLiteral: return ValueType.Logical;
            case DateLiteral: return ValueType.Date;
            case NameRef name when IsPageVariable(name.FullName): return ValueType.Number;
            case NameRef name when FindVariable(name) is { } variable:
                if (variable.Total != TotalKind.None) return ValueType.Number;
                if (_variablesInProgress.Contains(variable.Name) || ExpressionParser.TryParse(variable.Expression) is not { } inner) return ValueType.Unknown;
                _variablesInProgress.Push(variable.Name);
                try { return TypeOf(inner); } finally { _variablesInProgress.Pop(); }
            case NameRef name: return Resolve(name).Symbol.Type;
            case Unary { Operator: "NOT" }: return ValueType.Logical;
            case Unary: return ValueType.Number;
            case Binary { Operator: "+" or "-" } b:
                ValueType left = TypeOf(b.Left), right = TypeOf(b.Right);
                if (left == ValueType.Text || right == ValueType.Text) return ValueType.Text;
                if (left == ValueType.Date && right == ValueType.Date) return ValueType.Number;
                if (left == ValueType.Date || right == ValueType.Date) return ValueType.Date;
                return left == ValueType.Number || right == ValueType.Number || b.Operator == "-" ? ValueType.Number : ValueType.Unknown;
            case Binary { Operator: "*" or "/" or "%" or "^" }: return ValueType.Number;
            case Binary: return ValueType.Logical;
            case Call call:
                var name2 = FoxFunctions.Resolve(call.FullName);
                return name2 switch
                {
                    null => Stub(call).Type,
                    "IIF" when call.Arguments.Count == 3 => First(TypeOf(call.Arguments[1]), TypeOf(call.Arguments[2])),
                    "NVL" or "MAX" or "MIN" => call.Arguments.Select(TypeOf).FirstOrDefault(t => t != ValueType.Unknown),
                    "INLIST" or "BETWEEN" => ValueType.Logical,
                    "RECNO" => ValueType.Number,
                    _ => FoxFunctions.Find(name2)?.Returns ?? ValueType.Unknown,
                };
            default: return ValueType.Unknown;
        }
    }

    /// <summary>Records what the use of each name in the expression says about its type.</summary>
    public void Learn(Expr node, ValueType expected = ValueType.Unknown)
    {
        switch (node)
        {
            case NameRef name when IsPageVariable(name.FullName): break;
            case NameRef name when FindVariable(name) is { } variable:
                if (variable.Total != TotalKind.None || _variablesInProgress.Contains(variable.Name) || ExpressionParser.TryParse(variable.Expression) is not { } inner) break;
                _variablesInProgress.Push(variable.Name);
                Learn(inner, expected);
                _variablesInProgress.Pop();
                break;
            case NameRef name: Note(Resolve(name).Symbol, expected); break;
            case Unary u: Learn(u.Operand, u.Operator == "NOT" ? ValueType.Logical : ValueType.Number); break;
            case Binary { Operator: "AND" or "OR" } b: Learn(b.Left, ValueType.Logical); Learn(b.Right, ValueType.Logical); break;
            case Binary { Operator: "+" or "-" } b:
                ValueType left = TypeOf(b.Left), right = TypeOf(b.Right);
                if (left == ValueType.Date || right == ValueType.Date) { Learn(b.Left, left); Learn(b.Right, right); break; }
                if (expected == ValueType.Date)
                {
                    // date + days, days + date or date - days
                    Learn(b.Left, left == ValueType.Number ? left : ValueType.Date);
                    Learn(b.Right, left == ValueType.Number ? ValueType.Date : ValueType.Number);
                    break;
                }
                var sum = First(left, right, expected);
                Learn(b.Left, sum); Learn(b.Right, sum);
                break;
            case Binary { Operator: "*" or "/" or "%" or "^" } b: Learn(b.Left, ValueType.Number); Learn(b.Right, ValueType.Number); break;
            case Binary { Operator: "$" } b: Learn(b.Left, ValueType.Text); Learn(b.Right, ValueType.Text); break;
            case Binary b:
                var compared = First(TypeOf(b.Left), TypeOf(b.Right));
                Learn(b.Left, compared); Learn(b.Right, compared);
                break;
            case Call call: LearnCall(call, expected); break;
        }
    }

    private void LearnCall(Call call, ValueType expected)
    {
        var name = FoxFunctions.Resolve(call.FullName);
        switch (name)
        {
            case null:
                Note(Stub(call), expected);
                foreach (var argument in call.Arguments) Learn(argument);
                break;
            case "IIF" when call.Arguments.Count == 3:
                Learn(call.Arguments[0], ValueType.Logical);
                var result = First(TypeOf(call), expected);
                Learn(call.Arguments[1], result); Learn(call.Arguments[2], result);
                break;
            case "INLIST" or "BETWEEN" or "NVL" or "MAX" or "MIN":
                var common = call.Arguments.Select(TypeOf).FirstOrDefault(t => t != ValueType.Unknown);
                if (common == ValueType.Unknown && name is not ("INLIST" or "BETWEEN")) common = expected;
                foreach (var argument in call.Arguments) Learn(argument, common);
                break;
            default:
                var signature = FoxFunctions.Find(name)?.Arguments ?? [];
                for (var i = 0; i < call.Arguments.Count; i++) Learn(call.Arguments[i], i < signature.Length ? signature[i] : ValueType.Unknown);
                break;
        }
    }

    private static void Note(Symbol symbol, ValueType type) { if (symbol.Type == ValueType.Unknown) symbol.Type = type; }

    // ---- Code generation ----

    /// <exception cref="ExpressionException">The expression has no safe C# equivalent.</exception>
    public (string Code, ValueType Type) Translate(Expr node)
    {
        switch (node)
        {
            case StringLiteral s: return (Quote(s.Value), ValueType.Text);
            case NumberLiteral n: return (n.Value.ToString(CultureInfo.InvariantCulture) + "m", ValueType.Number);
            case BoolLiteral b: return (b.Value ? "true" : "false", ValueType.Logical);
            case DateLiteral { Value: null }: return ("DateTime.MinValue", ValueType.Date);
            case DateLiteral { Value: { } d }: return ($"new DateTime({d.Year}, {d.Month}, {d.Day}, {d.Hour}, {d.Minute}, {d.Second})", ValueType.Date);
            case NullLiteral: throw new ExpressionException(".NULL. is not supported");
            case NameRef name: return TranslateName(name);
            case Unary { Operator: "NOT" } u: return ("!" + As(u.Operand, ValueType.Logical), ValueType.Logical);
            case Unary u: return ($"(-{As(u.Operand, ValueType.Number)})", ValueType.Number);
            case Binary b: return TranslateBinary(b);
            case Call c: return TranslateCall(c);
            default: throw new ExpressionException("unsupported expression");
        }
    }

    public string As(Expr node, ValueType wanted)
    {
        var (code, type) = Translate(node);
        if (type == wanted || wanted == ValueType.Unknown) return code;
        return wanted switch
        {
            ValueType.Text => $"{Helper("VfpText")}({code})",
            ValueType.Number => $"{Helper("VfpNumber")}({code})",
            ValueType.Date => $"{Helper("VfpDate")}({code})",
            _ => $"{Helper("VfpLogical")}({code})",
        };
    }

    private string Helper(string name) { _helpers.Add(name); return name; }

    private (string, ValueType) TranslateName(NameRef name)
    {
        switch (name.FullName.ToUpperInvariant())
        {
            // Page and TotalPages are integers; Page# and TotalPages# are text macros that cannot be calculated with.
            case "_PAGENO": return ("[Page]", ValueType.Number);
            case "_PAGETOTAL": return ("[TotalPages]", ValueType.Number);
        }
        if (FindVariable(name) is { } variable)
        {
            if (variable.Total != TotalKind.None) return ($"{Helper("VfpNumber")}([{TotalName(variable)}])", ValueType.Number);
            if (_variablesInProgress.Contains(variable.Name))
                throw new ExpressionException($"report variable {variable.Name} refers to its own previous value");
            _variablesInProgress.Push(variable.Name);
            try { return Translate(ExpressionParser.Parse(variable.Expression)); }
            finally { _variablesInProgress.Pop(); }
        }
        var (symbol, code) = Resolve(name);
        Note(symbol, ValueType.Text);
        return (code, symbol.Type);
    }

    private (string, ValueType) TranslateBinary(Binary b)
    {
        const ValueType text = ValueType.Text, number = ValueType.Number, logical = ValueType.Logical, date = ValueType.Date;
        switch (b.Operator)
        {
            case "AND": return ($"({As(b.Left, logical)} && {As(b.Right, logical)})", logical);
            case "OR": return ($"({As(b.Left, logical)} || {As(b.Right, logical)})", logical);
            case "*" or "%": return ($"({As(b.Left, number)} {b.Operator} {As(b.Right, number)})", number);
            case "/": return ($"{Helper("VfpDivide")}({As(b.Left, number)}, {As(b.Right, number)})", number);
            case "^": return ($"{Helper("VfpPower")}({As(b.Left, number)}, {As(b.Right, number)})", number);
            case "$": return ($"({As(b.Right, text)}.IndexOf({As(b.Left, text)}, StringComparison.Ordinal) >= 0)", logical);
        }
        // Generating both sides first settles the type of names nothing else is known about.
        ValueType left = Translate(b.Left).Type, right = Translate(b.Right).Type;
        if (b.Operator is "+" or "-")
        {
            if (left == text || right == text)
                return b.Operator == "+"
                    ? ($"({As(b.Left, text)} + {As(b.Right, text)})", text)
                    // "a" - "b" moves the trailing blanks of "a" to the end.
                    : ($"({As(b.Left, text)}.TrimEnd() + {As(b.Right, text)})", text);
            if (left == date && right == date && b.Operator == "-") return ($"((decimal)({As(b.Left, date)} - {As(b.Right, date)}).TotalDays)", number);
            if (left == date) return ($"{As(b.Left, date)}.AddDays((double)({(b.Operator == "-" ? "-" : "")}{As(b.Right, number)}))", date);
            if (right == date && b.Operator == "+") return ($"{As(b.Right, date)}.AddDays((double){As(b.Left, number)})", date);
            return ($"({As(b.Left, number)} {b.Operator} {As(b.Right, number)})", number);
        }

        var negate = b.Operator == "<>";
        if (b.Operator is "=" or "==" or "<>" && (b.Left is DateLiteral { Value: null } || b.Right is DateLiteral { Value: null }))
            return ($"{(negate ? "!" : "")}{Helper("VfpEmpty")}({As(b.Left is DateLiteral ? b.Right : b.Left, date)})", logical);
        var type = left == right ? left : left == text ? right : left;
        string l = As(b.Left, type), r = As(b.Right, type);
        if (type == text)
            return b.Operator switch
            {
                "=" or "<>" => ($"{(negate ? "!" : "")}{Helper("VfpEqual")}({l}, {r})", logical),
                "==" => ($"({l} == {r})", logical),
                _ => ($"(string.CompareOrdinal({l}, {r}) {b.Operator} 0)", logical),
            };
        return ($"({l} {b.Operator switch { "=" => "==", "<>" => "!=", var op => op }} {r})", logical);
    }

    private (string, ValueType) TranslateCall(Call call)
    {
        var arguments = call.Arguments;
        var name = FoxFunctions.Resolve(call.FullName);
        switch (name)
        {
            case null:
                var stub = Stub(call);
                Note(stub, ValueType.Text);
                _calledStubs.Add(stub);
                return ($"{stub.Name}({string.Join(", ", arguments.Select(a => Translate(a).Code))})", stub.Type);
            case "IIF" when arguments.Count == 3:
                var type = Translate(arguments[1]).Type;
                return ($"({As(arguments[0], ValueType.Logical)} ? {As(arguments[1], type)} : {As(arguments[2], type)})", type);
            case "NVL" when arguments.Count == 2:
                var (value, valueType) = Translate(arguments[0]);
                return ($"({HelperFor("ISNULL")}({value}) ? {As(arguments[1], valueType)} : {value})", valueType);
            case "INLIST" when arguments.Count >= 2:
                return ("(" + string.Join(" || ", arguments.Skip(1).Select(a => TranslateBinary(new Binary("=", arguments[0], a)).Item1)) + ")", ValueType.Logical);
            case "BETWEEN" when arguments.Count == 3:
                return ($"({TranslateBinary(new Binary(">=", arguments[0], arguments[1])).Item1} && {TranslateBinary(new Binary("<=", arguments[0], arguments[2])).Item1})", ValueType.Logical);
            case "MAX" or "MIN" when arguments.Count >= 2 && Translate(arguments[0]).Type == ValueType.Number:
                return (arguments.Skip(1).Aggregate(As(arguments[0], ValueType.Number),
                    (code, a) => $"Math.{(name == "MAX" ? "Max" : "Min")}({code}, {As(a, ValueType.Number)})"), ValueType.Number);
            case "RECNO" when arguments.Count == 0: return ("[Row#]", ValueType.Number);
        }
        if (FoxFunctions.Find(name) is not { } function || arguments.Count > function.Arguments.Length)
            throw new ExpressionException($"{name}() cannot be used with these arguments");
        // Only trailing arguments may be missing, and only where the helper has a default.
        var required = function.Code.Split('\n')[0].Split(')')[0].Split(',').Count(p => p.Contains("object ") && !p.Contains('='));
        if (arguments.Count < Math.Max(required, name == "EMPTY" ? 1 : 0)) throw new ExpressionException($"{name}() is missing an argument");
        return ($"{HelperFor(name)}({string.Join(", ", arguments.Select((a, i) => As(a, function.Arguments[i])))})", function.Returns);
    }

    private string HelperFor(string function) => Helper(FoxFunctions.HelperName(FoxFunctions.Find(function)!));

    /// <summary>A C# string literal without raw brackets, because FastReport gives those a meaning everywhere.</summary>
    public static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        foreach (var c in value)
            result.Append(c switch
            {
                '"' => "\\\"", '\\' => @"\\",
                '[' or ']' or '{' or '}' or '<' or '>' or < ' ' => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        return result.Append('"').ToString();
    }
}
