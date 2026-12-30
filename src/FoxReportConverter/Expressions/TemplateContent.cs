using FoxReportConverter.Model;

namespace FoxReportConverter.Expressions;

public enum SegmentKind { Text, PageNumber, PageCount, Date, Time, Field, Expression }

/// <summary>A piece of a report field as shown in a document template.</summary>
public sealed record Segment(SegmentKind Kind, string Value)
{
    /// <summary>The parsed source of a field or expression segment.</summary>
    public Expr? Node { get; init; }

    /// <summary>What to show where no live value is available.</summary>
    public string Display => Kind switch
    {
        SegmentKind.Text => Value,
        SegmentKind.PageNumber => "«page»",
        SegmentKind.PageCount => "«pages»",
        SegmentKind.Date => "«date»",
        SegmentKind.Time => "«time»",
        _ => $"«{Value}»",
    };
}

/// <summary>Splits a field expression into constant text, page numbers, dates and placeholders.</summary>
public static class TemplateContent
{
    public static IReadOnlyList<Segment> Of(FieldItem field)
    {
        if (field.Total != TotalKind.None) return [new Segment(SegmentKind.Expression, $"{field.Total.ToString().ToUpperInvariant()}({field.Expression})")];
        return ExpressionParser.TryParse(field.Expression) is { } tree ? Of(tree, field.Expression) : [new Segment(SegmentKind.Expression, field.Expression)];
    }

    public static IReadOnlyList<Segment> Of(Expr tree, string source)
    {
        var segments = new List<Segment>();
        Add(tree);
        return segments;

        void Add(Expr node)
        {
            switch (Unwrap(node))
            {
                case StringLiteral text: AddText(text.Value); break;
                case Binary { Operator: "+" } sum when IsText(sum): Add(sum.Left); Add(sum.Right); break;
                case NameRef name when Special(name.FullName) is { } kind: segments.Add(new Segment(kind, name.FullName)); break;
                case NameRef name: segments.Add(new Segment(SegmentKind.Field, name.FullName) { Node = node }); break;
                case Call { Arguments.Count: 0 } call when FoxFunctions.Resolve(call.FullName) is "DATE" or "DATETIME": segments.Add(new Segment(SegmentKind.Date, call.FullName)); break;
                case Call { Arguments.Count: 0 } call when FoxFunctions.Resolve(call.FullName) == "TIME": segments.Add(new Segment(SegmentKind.Time, call.FullName)); break;
                case Call { Arguments: [StringLiteral merge] } call when call.FullName.Equals("TEXTMERGE", StringComparison.OrdinalIgnoreCase): AddMerge(merge.Value); break;
                default: segments.Add(new Segment(SegmentKind.Expression, source[node.Start..node.End].Trim()) { Node = node }); break;
            }
        }

        void AddText(string text)
        {
            if (text.Length == 0) return;
            if (segments is [.., { Kind: SegmentKind.Text } last]) segments[^1] = last with { Value = last.Value + text };
            else segments.Add(new Segment(SegmentKind.Text, text));
        }

        // TEXTMERGE("Page <<_PAGENO>> of <<_PAGETOTAL>>")
        void AddMerge(string text)
        {
            var parts = text.Split("<<");
            AddText(parts[0]);
            foreach (var part in parts.Skip(1))
            {
                var end = part.IndexOf(">>", StringComparison.Ordinal);
                if (end < 0) { AddText("<<" + part); continue; }
                var inner = part[..end].Trim();
                if (ExpressionParser.TryParse(inner) is { } node) segments.AddRange(Of(node, inner));
                else segments.Add(new Segment(SegmentKind.Expression, inner));
                AddText(part[(end + 2)..]);
            }
        }
    }

    private static SegmentKind? Special(string name) => name.ToUpperInvariant() switch
    {
        "_PAGENO" => SegmentKind.PageNumber,
        "_PAGETOTAL" => SegmentKind.PageCount,
        _ => null,
    };

    /// <summary>Drops conversions that do not matter for a placeholder, e.g. ALLTRIM(STR(_PAGENO)).</summary>
    private static Expr Unwrap(Expr node)
    {
        if (node is not Call { Arguments.Count: > 0 } call) return node;
        var name = FoxFunctions.Resolve(call.FullName);
        if (name is "ALLTRIM" or "LTRIM" or "RTRIM" or "TRIM") return Unwrap(call.Arguments[0]);
        if (name is "STR" or "TRANSFORM" or "DTOC" or "PADL" or "PADR" or "INT")
        {
            var inner = Unwrap(call.Arguments[0]);
            if (inner is NameRef n && Special(n.FullName) is not null) return inner;
            if (inner is Call { Arguments.Count: 0 } c && FoxFunctions.Resolve(c.FullName) is "DATE" or "DATETIME") return inner;
        }
        return node;
    }

    // "+" also adds numbers; only split when text is visibly involved.
    private static bool IsText(Expr node) => node switch
    {
        StringLiteral => true,
        Binary { Operator: "+" } b => IsText(b.Left) || IsText(b.Right),
        Call c => FoxFunctions.Resolve(c.FullName) is { } name && FoxFunctions.Find(name)?.Returns == ValueType.Text,
        _ => false,
    };
}
