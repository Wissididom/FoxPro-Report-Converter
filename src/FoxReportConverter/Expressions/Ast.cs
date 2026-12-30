namespace FoxReportConverter.Expressions;

/// <summary>A node of a parsed Visual FoxPro expression. Start/End delimit its source text.</summary>
public abstract record Expr { public int Start { get; init; } public int End { get; init; } }

public sealed record StringLiteral(string Value) : Expr;
public sealed record NumberLiteral(decimal Value) : Expr;
public sealed record BoolLiteral(bool Value) : Expr;
public sealed record NullLiteral : Expr;
/// <summary>A date or datetime constant; null is FoxPro's empty date.</summary>
public sealed record DateLiteral(DateTime? Value) : Expr;
/// <summary>A dotted name such as <c>customer.name</c>, <c>m.total</c> or <c>thisform.text1.value</c>.</summary>
public sealed record NameRef(IReadOnlyList<string> Parts) : Expr { public string FullName => string.Join('.', Parts); }
/// <summary>A function or method call, or an array access, which looks the same in FoxPro.</summary>
public sealed record Call(IReadOnlyList<string> Name, IReadOnlyList<Expr> Arguments) : Expr { public string FullName => string.Join('.', Name); }
public sealed record Unary(string Operator, Expr Operand) : Expr;
public sealed record Binary(string Operator, Expr Left, Expr Right) : Expr;

public sealed class ExpressionException(string message) : Exception(message);
