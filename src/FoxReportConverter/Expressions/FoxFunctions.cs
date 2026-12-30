namespace FoxReportConverter.Expressions;

public enum ValueType { Unknown, Text, Number, Date, Logical }

/// <summary>Signature of a FoxPro function and the C# helper that emulates it in a FastReport script.</summary>
internal sealed record FoxFunction(string Name, ValueType Returns, ValueType[] Arguments, string Code);

internal static class FoxFunctions
{
    private const ValueType T = ValueType.Text, N = ValueType.Number, D = ValueType.Date, L = ValueType.Logical, X = ValueType.Unknown;

    /// <summary>Helpers used by other helpers.</summary>
    public static readonly IReadOnlyDictionary<string, string> Support = new Dictionary<string, string>
    {
        ["VfpText"] = """
            private static string VfpText(object value)
            {
              if (value == null || value is DBNull) return "";
              if (value is DateTime) return VfpEmpty(value) ? "" : ((DateTime)value).ToShortDateString();
              if (value is bool) return (bool)value ? ".T." : ".F.";
              return Convert.ToString(value);
            }
            """,
        ["VfpNumber"] = """
            private static decimal VfpNumber(object value)
            {
              if (value == null || value is DBNull) return 0;
              if (value is string)
              {
                Match match = Regex.Match((string)value, @"^\s*[-+]?(\d+(\.\d*)?|\.\d+)");
                return match.Success ? decimal.Parse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
              }
              return Convert.ToDecimal(value);
            }
            """,
        ["VfpInt"] = "private static int VfpInt(object value) { return (int)VfpNumber(value); }",
        ["VfpDate"] = """
            private static DateTime VfpDate(object value)
            {
              if (value is DateTime) return (DateTime)value;
              DateTime result;
              return DateTime.TryParse(VfpText(value), out result) ? result : DateTime.MinValue;
            }
            """,
        ["VfpLogical"] = """
            private static bool VfpLogical(object value)
            {
              if (value is bool) return (bool)value;
              string text = VfpText(value).Trim().Trim('.').ToUpperInvariant();
              return text == "T" || text == "Y" || text == "TRUE" || text == "1";
            }
            """,
        ["VfpEmpty"] = """
            private static bool VfpEmpty(object value)
            {
              if (value == null || value is DBNull) return false;
              if (value is string) return ((string)value).Trim().Length == 0;
              if (value is bool) return !(bool)value;
              // 1899-12-30 is how FoxPro's empty dates often arrive through ODBC/OLE DB.
              if (value is DateTime) return (DateTime)value <= new DateTime(1899, 12, 30);
              return VfpNumber(value) == 0;
            }
            """,
        // With SET EXACT OFF, FoxPro compares only up to the length of the right operand.
        ["VfpEqual"] = "private static bool VfpEqual(string left, string right) { return (left ?? \"\").TrimEnd().StartsWith((right ?? \"\").TrimEnd(), StringComparison.Ordinal); }",
        ["VfpPower"] = "private static decimal VfpPower(decimal x, decimal y) { return (decimal)Math.Pow((double)x, (double)y); }",
        ["VfpDivide"] = "private static decimal VfpDivide(decimal x, decimal y) { return y == 0 ? 0 : x / y; }",
        ["VfpMask"] = """
            private static string VfpMask(string value, string mask, bool literalMask)
            {
              StringBuilder result = new StringBuilder();
              int next = 0;
              foreach (char c in mask)
              {
                bool placeholder = "9#XxAaNnLlYyWw!".IndexOf(c) >= 0;
                if (!placeholder) { result.Append(c); if (!literalMask) next++; continue; }
                if (next >= value.Length) break;
                result.Append(c == '!' ? char.ToUpper(value[next]) : value[next]);
                next++;
              }
              return result.ToString();
            }
            """,
    };

    private static readonly FoxFunction[] All =
    [
        new("ALLTRIM", T, [T], "private static string VfpAllTrim(object s) { return VfpText(s).Trim(); }"),
        new("LTRIM", T, [T], "private static string VfpLTrim(object s) { return VfpText(s).TrimStart(); }"),
        new("RTRIM", T, [T], "private static string VfpRTrim(object s) { return VfpText(s).TrimEnd(); }"),
        new("TRIM", T, [T], "private static string VfpTrim(object s) { return VfpText(s).TrimEnd(); }"),
        new("UPPER", T, [T], "private static string VfpUpper(object s) { return VfpText(s).ToUpper(); }"),
        new("LOWER", T, [T], "private static string VfpLower(object s) { return VfpText(s).ToLower(); }"),
        new("PROPER", T, [T], "private static string VfpProper(object s) { return CultureInfo.CurrentCulture.TextInfo.ToTitleCase(VfpText(s).ToLower()); }"),
        new("LEFT", T, [T, N], "private static string VfpLeft(object s, object n) { string t = VfpText(s); return t.Substring(0, Math.Max(0, Math.Min(t.Length, VfpInt(n)))); }"),
        new("RIGHT", T, [T, N], "private static string VfpRight(object s, object n) { string t = VfpText(s); return t.Substring(t.Length - Math.Max(0, Math.Min(t.Length, VfpInt(n)))); }"),
        new("SUBSTR", T, [T, N, N], """
            private static string VfpSubstr(object s, object start, object length = null)
            {
              string t = VfpText(s);
              int from = Math.Max(1, VfpInt(start)) - 1;
              if (from >= t.Length) return "";
              return t.Substring(from, length == null ? t.Length - from : Math.Max(0, Math.Min(t.Length - from, VfpInt(length))));
            }
            """),
        new("LEN", N, [T], "private static decimal VfpLen(object s) { return VfpText(s).Length; }"),
        new("AT", N, [T, T], "private static decimal VfpAt(object find, object s) { return VfpText(s).IndexOf(VfpText(find), StringComparison.Ordinal) + 1; }"),
        new("ATC", N, [T, T], "private static decimal VfpAtc(object find, object s) { return VfpText(s).IndexOf(VfpText(find), StringComparison.OrdinalIgnoreCase) + 1; }"),
        new("OCCURS", N, [T, T], "private static decimal VfpOccurs(object find, object s) { return VfpText(find).Length == 0 ? 0 : VfpText(s).Split(new string[] { VfpText(find) }, StringSplitOptions.None).Length - 1; }"),
        new("SPACE", T, [N], "private static string VfpSpace(object n) { return new string(' ', Math.Max(0, VfpInt(n))); }"),
        new("REPLICATE", T, [T, N], "private static string VfpReplicate(object s, object n) { return new StringBuilder().Insert(0, VfpText(s), Math.Max(0, VfpInt(n))).ToString(); }"),
        new("PADL", T, [X, N, T], "private static string VfpPadL(object s, object n, object c = null) { return VfpLeft(VfpText(s), n).PadLeft(VfpInt(n), c == null ? ' ' : VfpText(c)[0]); }"),
        new("PADR", T, [X, N, T], "private static string VfpPadR(object s, object n, object c = null) { return VfpLeft(VfpText(s), n).PadRight(VfpInt(n), c == null ? ' ' : VfpText(c)[0]); }"),
        new("PADC", T, [X, N, T], "private static string VfpPadC(object s, object n, object c = null) { string t = VfpLeft(VfpText(s), n); char p = c == null ? ' ' : VfpText(c)[0]; return t.PadLeft(t.Length + (VfpInt(n) - t.Length) / 2, p).PadRight(VfpInt(n), p); }"),
        new("STRTRAN", T, [T, T, T], "private static string VfpStrtran(object s, object find, object replace = null) { return VfpText(find).Length == 0 ? VfpText(s) : VfpText(s).Replace(VfpText(find), VfpText(replace)); }"),
        new("CHRTRAN", T, [T, T, T], """
            private static string VfpChrtran(object s, object find, object replace)
            {
              string from = VfpText(find), to = VfpText(replace);
              StringBuilder result = new StringBuilder();
              foreach (char c in VfpText(s))
              {
                int i = from.IndexOf(c);
                if (i < 0) result.Append(c); else if (i < to.Length) result.Append(to[i]);
              }
              return result.ToString();
            }
            """),
        new("CHR", T, [N], "private static string VfpChr(object n) { return ((char)VfpInt(n)).ToString(); }"),
        new("ASC", N, [T], "private static decimal VfpAsc(object s) { string t = VfpText(s); return t.Length == 0 ? 0 : (int)t[0]; }"),
        new("STR", T, [N, N, N], """
            private static string VfpStr(object n, object length = null, object decimals = null)
            {
              int width = length == null ? 10 : VfpInt(length);
              string t = Math.Round(VfpNumber(n), decimals == null ? 0 : VfpInt(decimals), MidpointRounding.AwayFromZero)
                .ToString("F" + (decimals == null ? 0 : VfpInt(decimals)), CultureInfo.InvariantCulture);
              return t.Length > width ? new string('*', width) : t.PadLeft(width);
            }
            """),
        new("VAL", N, [T], "private static decimal VfpVal(object s) { return VfpNumber(VfpText(s)); }"),
        new("TRANSFORM", T, [X, T], """
            private static string VfpTransform(object value, object format = null)
            {
              string picture = VfpText(format).Trim();
              if (picture.Length == 0) return VfpText(value);
              string codes = "", mask = picture;
              if (picture[0] == '@')
              {
                int space = picture.IndexOf(' ');
                codes = (space < 0 ? picture : picture.Substring(0, space)).ToUpperInvariant();
                mask = space < 0 ? "" : picture.Substring(space + 1).Trim();
              }
              if (value is string)
              {
                string text = (string)value;
                if (codes.IndexOf('!') >= 0) text = text.ToUpper();
                return mask.Length == 0 ? text : VfpMask(text, mask, codes.IndexOf('R') >= 0);
              }
              if (value is DateTime || value is bool || value == null || value is DBNull) return VfpText(value);
              decimal number = VfpNumber(value);
              if (codes.IndexOf('Z') >= 0 && number == 0) return "";
              if (codes.IndexOf('L') >= 0) return number.ToString(new string('0', Math.Max(1, mask.Length)));
              if (mask.Length == 0) return number.ToString();
              int point = mask.LastIndexOf('.');
              int decimals = point < 0 ? 0 : mask.Length - point - 1;
              return number.ToString((mask.IndexOf(',') >= 0 ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : ""));
            }
            """),
        new("DTOC", T, [D], "private static string VfpDtoc(object d) { return VfpText(VfpDate(d)); }"),
        new("DTOS", T, [D], "private static string VfpDtos(object d) { return VfpEmpty(VfpDate(d)) ? \"        \" : VfpDate(d).ToString(\"yyyyMMdd\"); }"),
        new("TTOC", T, [D], "private static string VfpTtoc(object d) { return VfpEmpty(VfpDate(d)) ? \"\" : VfpDate(d).ToString(); }"),
        new("CTOD", D, [T], "private static DateTime VfpCtod(object s) { return VfpDate(s).Date; }"),
        new("CTOT", D, [T], "private static DateTime VfpCtot(object s) { return VfpDate(s); }"),
        new("TTOD", D, [D], "private static DateTime VfpTtod(object d) { return VfpDate(d).Date; }"),
        new("DATE", D, [], "private static DateTime VfpDate() { return DateTime.Today; }"),
        new("DATETIME", D, [], "private static DateTime VfpDatetime() { return DateTime.Now; }"),
        new("TIME", T, [], "private static string VfpTime() { return DateTime.Now.ToString(\"HH:mm:ss\"); }"),
        new("YEAR", N, [D], "private static decimal VfpYear(object d) { return VfpEmpty(VfpDate(d)) ? 0 : VfpDate(d).Year; }"),
        new("MONTH", N, [D], "private static decimal VfpMonth(object d) { return VfpEmpty(VfpDate(d)) ? 0 : VfpDate(d).Month; }"),
        new("DAY", N, [D], "private static decimal VfpDay(object d) { return VfpEmpty(VfpDate(d)) ? 0 : VfpDate(d).Day; }"),
        new("DOW", N, [D], "private static decimal VfpDow(object d) { return (int)VfpDate(d).DayOfWeek + 1; }"),
        new("CDOW", T, [D], "private static string VfpCdow(object d) { return VfpEmpty(VfpDate(d)) ? \"\" : VfpDate(d).ToString(\"dddd\"); }"),
        new("CMONTH", T, [D], "private static string VfpCmonth(object d) { return VfpEmpty(VfpDate(d)) ? \"\" : VfpDate(d).ToString(\"MMMM\"); }"),
        new("GOMONTH", D, [D, N], "private static DateTime VfpGomonth(object d, object n) { return VfpEmpty(VfpDate(d)) ? DateTime.MinValue : VfpDate(d).AddMonths(VfpInt(n)); }"),
        new("ABS", N, [N], "private static decimal VfpAbs(object n) { return Math.Abs(VfpNumber(n)); }"),
        new("INT", N, [N], "private static decimal VfpTruncate(object n) { return Math.Truncate(VfpNumber(n)); }"),
        new("CEILING", N, [N], "private static decimal VfpCeiling(object n) { return Math.Ceiling(VfpNumber(n)); }"),
        new("FLOOR", N, [N], "private static decimal VfpFloor(object n) { return Math.Floor(VfpNumber(n)); }"),
        new("ROUND", N, [N, N], """
            private static decimal VfpRound(object n, object decimals)
            {
              int places = VfpInt(decimals);
              if (places >= 0) return Math.Round(VfpNumber(n), places, MidpointRounding.AwayFromZero);
              decimal scale = (decimal)Math.Pow(10, -places);
              return Math.Round(VfpNumber(n) / scale, MidpointRounding.AwayFromZero) * scale;
            }
            """),
        new("MOD", N, [N, N], "private static decimal VfpMod(object x, object y) { decimal b = VfpNumber(y); return b == 0 ? 0 : VfpNumber(x) - b * Math.Floor(VfpNumber(x) / b); }"),
        new("SIGN", N, [N], "private static decimal VfpSign(object n) { return Math.Sign(VfpNumber(n)); }"),
        new("EMPTY", L, [X], ""),
        new("ISNULL", L, [X], "private static bool VfpIsNull(object value) { return value == null || value is DBNull; }"),
        new("ISBLANK", L, [X], "private static bool VfpIsBlank(object value) { return value == null || value is DBNull || VfpEmpty(value); }"),
    ];

    private static readonly Dictionary<string, FoxFunction> ByName = All.ToDictionary(f => f.Name);
    // Handled by the translator itself, but listed so that abbreviations resolve.
    private static readonly string[] Special = ["IIF", "NVL", "INLIST", "BETWEEN", "MAX", "MIN", "RECNO"];

    /// <summary>FoxPro accepts function names shortened to four or more letters, e.g. ALLT() or TRAN().</summary>
    public static string? Resolve(string name)
    {
        var upper = name.ToUpperInvariant();
        if (ByName.ContainsKey(upper) || Special.Contains(upper)) return upper;
        return upper.Length < 4 ? null : ByName.Keys.Concat(Special).FirstOrDefault(f => f.StartsWith(upper, StringComparison.Ordinal));
    }

    public static FoxFunction? Find(string resolvedName) => ByName.GetValueOrDefault(resolvedName);

    /// <summary>Name of the C# helper, taken from its declaration.</summary>
    public static string HelperName(FoxFunction function) =>
        function.Code.Length == 0 ? "VfpEmpty" : function.Code[..function.Code.IndexOf('(')].Split(' ')[^1];

    /// <summary>Returns the source of the given helpers and everything they call.</summary>
    public static IEnumerable<string> CollectCode(IEnumerable<string> helperNames)
    {
        var available = Support.Select(s => (Name: s.Key, Code: s.Value))
            .Concat(All.Where(f => f.Code.Length > 0).Select(f => (Name: HelperName(f), f.Code))).ToList();
        var wanted = new HashSet<string>(helperNames);
        var queue = new Queue<string>(wanted);
        while (queue.TryDequeue(out var name))
            foreach (var (_, code) in available.Where(a => a.Name == name))
                foreach (var (other, _) in available)
                    if (code.Contains(other + "(", StringComparison.Ordinal) && wanted.Add(other)) queue.Enqueue(other);
        return available.Where(a => wanted.Contains(a.Name)).Select(a => a.Code);
    }
}
