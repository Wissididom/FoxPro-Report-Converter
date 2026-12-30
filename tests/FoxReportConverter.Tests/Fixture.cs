using System.Buffers.Binary;
using System.Text;

namespace FoxReportConverter.Tests;

/// <summary>Builds small reports in both source formats from the same records.</summary>
internal sealed class Fixture
{
    private const double Separator = 2083.333;
    private readonly List<Dictionary<string, string>> _rows = [];
    private double _top;

    public static Encoding Cp1252 { get; } = GetEncoding();
    private static Encoding GetEncoding() { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding(1252); }

    public Fixture Add(int type, params (string Name, object Value)[] fields)
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["platform"] = "WINDOWS", ["objtype"] = type.ToString() };
        foreach (var name in new[] { "penred", "pengreen", "penblue", "fillred", "fillgreen", "fillblue" }) row[name] = "-1";
        foreach (var (name, value) in fields)
            row[name] = value switch { bool b => b ? ".T." : ".F.", IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture), _ => value.ToString()! };
        _rows.Add(row);
        return this;
    }

    public Fixture Header(string printer = "ORIENTATION=0\r\nPAPERSIZE=9\r\n", double margin = 0) =>
        Add(1, ("objcode", 53), ("vpos", 1), ("hpos", margin), ("width", 79000), ("expr", printer));

    /// <summary>Objects added after a band are positioned inside it.</summary>
    public Fixture Band(int code, double height, string expr = "", params (string, object)[] more)
    {
        _top = _rows.Where(r => r["objtype"] == "9").Sum(r => double.Parse(r["height"], System.Globalization.CultureInfo.InvariantCulture) + Separator);
        return Add(9, [("objcode", code), ("height", height), ("expr", expr), .. more]);
    }

    public Fixture Label(string text, double x = 1000, double y = 200, params (string, object)[] more) =>
        Add(5, [("vpos", _top + y), ("hpos", x), ("width", 15000), ("height", 1700), ("mode", 1), ("fontface", "Arial"), ("fontsize", 10), ("supalways", true), ("expr", $"\"{text}\""), .. more]);

    public Fixture Field(string expr, double x = 1000, double y = 200, params (string, object)[] more) =>
        Add(8, [("vpos", _top + y), ("hpos", x), ("width", 20000), ("height", 1700), ("mode", 1), ("fontface", "Arial"), ("fontsize", 10), ("fillchar", "C"), ("supalways", true), ("resettotal", 1), ("expr", expr), .. more]);

    /// <summary>A title, page header, one group with a subtotal, detail, page footer and summary.</summary>
    public static Fixture Invoice() => new Fixture().Header(margin: 5000)
        .Band(0, 4000).Label("Übersicht [2024]", more: ("fontstyle", 5))
        .Band(1, 3000).Label("Name").Add(6, ("vpos", 4000 + Separator + 2500), ("hpos", 0), ("width", 70000), ("height", 104.167), ("offset", 1), ("pensize", 1), ("penpat", 8))
        .Band(3, 2500, "orders.city").Field("orders.city", more: ("fontstyle", 1))
        .Band(4, 2000).Field("ALLT(orders.name)").Field("orders.amount", 40000, 200, ("fillchar", "N"), ("picture", "\"999,999.99\""), ("offset", 1), ("supexpr", "orders.amount # 0"))
        .Band(5, 2500).Field("orders.amount", 40000, 200, ("fillchar", "N"), ("totaltype", 2), ("resettotal", 6), ("picture", "\"999,999.99\""))
        .Band(7, 2500).Field("'Seite ' + ALLTRIM(STR(_PAGENO)) + ' / ' + TRANSFORM(_PAGETOTAL)")
        .Band(8, 3000).Field("orders.amount", 40000, 200, ("fillchar", "N"), ("totaltype", 2), ("resettotal", 1));

    public string WriteFr2(string folder, string name = "test.fr2")
    {
        string[] memos = ["picture", "tag", "tag2", "penred", "style", "expr", "supexpr", "comment", "user"];
        var text = new StringBuilder("*< FOXBIN2PRG: Version=\"1.21\" SourceFile=\"test.frx\" CPID=\"1252\" />\r\n*\r\n");
        foreach (var row in _rows)
        {
            text.Append("<Reportes \r\n\t").AppendJoin(' ', row.Where(f => !memos.Contains(f.Key)).Select(f => $"{f.Key}=\"{f.Value}\"")).Append(" >\r\n");
            foreach (var memo in memos) text.Append($"\t<{memo}><![CDATA[{row.GetValueOrDefault(memo)}]]>\r\n");
            text.Append("</Reportes>\r\n");
        }
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Cp1252.GetBytes(text.ToString()));
        return path;
    }

    /// <summary>Writes the binary table with its memo file.</summary>
    public string WriteFrx(string folder, string name = "TEST.FRX")
    {
        var names = _rows.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string[] memoNames = ["picture", "tag", "tag2", "expr", "supexpr", "style", "name", "fontface"];
        var columns = names.Select(n => (Name: n.ToUpperInvariant(), Memo: memoNames.Contains(n), Logical: _rows.Any(r => r.GetValueOrDefault(n) is ".T." or ".F.")))
            .Select(c => (c.Name, Type: c.Memo ? 'M' : c.Logical ? 'L' : 'C', Length: c.Memo ? 4 : c.Logical ? 1 : 20)).ToList();

        const int blockSize = 64;
        var memo = new MemoryStream();
        memo.Write(new byte[512]);
        var rows = new MemoryStream();
        void WriteRow(Dictionary<string, string> row, char mark)
        {
            rows.WriteByte((byte)mark);
            foreach (var column in columns)
            {
                var value = row.GetValueOrDefault(column.Name) ?? "";
                if (column.Type != 'M') { rows.Write(Encoding.ASCII.GetBytes((column.Type == 'L' ? value == ".T." ? "T" : "F" : value).PadRight(column.Length))); continue; }
                var block = 0;
                if (value.Length > 0)
                {
                    block = (int)(memo.Position / blockSize);
                    var bytes = Cp1252.GetBytes(value);
                    var head = new byte[8];
                    BinaryPrimitives.WriteInt32BigEndian(head, 1);
                    BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), bytes.Length);
                    memo.Write(head); memo.Write(bytes);
                    while (memo.Position % blockSize != 0) memo.WriteByte(0);
                }
                rows.Write(BitConverter.GetBytes(block));
            }
        }
        WriteRow(new() { ["platform"] = "WINDOWS", ["objtype"] = "5", ["expr"] = "\"deleted\"" }, '*');
        foreach (var row in _rows) WriteRow(row, ' ');

        var header = new byte[32 + columns.Count * 32 + 1 + 263];
        header[0] = 0x30;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), _rows.Count + 1);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(8), (short)header.Length);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(10), (short)(1 + columns.Sum(c => c.Length)));
        header[29] = 3;
        for (var i = 0; i < columns.Count; i++)
        {
            Encoding.ASCII.GetBytes(columns[i].Name).CopyTo(header, 32 + i * 32);
            header[32 + i * 32 + 11] = (byte)columns[i].Type;
            header[32 + i * 32 + 16] = (byte)columns[i].Length;
        }
        header[32 + columns.Count * 32] = 0x0D;

        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [.. header, .. rows.ToArray(), 0x1A]);
        var memoBytes = memo.ToArray();
        BinaryPrimitives.WriteInt16BigEndian(memoBytes.AsSpan(6), blockSize);
        // Different case, as is common on files that come from Windows.
        File.WriteAllBytes(Path.ChangeExtension(path, ".frt"), memoBytes);
        return path;
    }
}

public abstract class FolderTest : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("frxtest").FullName;
    public void Dispose() { Directory.Delete(Folder, recursive: true); GC.SuppressFinalize(this); }
}
