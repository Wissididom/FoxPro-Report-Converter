using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace FoxReportConverter.Input;

/// <summary>Minimal reader for Visual FoxPro tables (FRX) and their memo files (FRT).</summary>
internal static class DbfReader
{
    private sealed record Column(string Name, char Type, int Offset, int Length);

    public static FrxFile Read(byte[] table, byte[]? memo, int? codePage)
    {
        if (table.Length < 33) throw new InvalidDataException("The file is too short to be a FoxPro table.");

        var rowCount = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(4));
        int headerSize = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(8));
        int rowSize = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(10));
        if (rowSize == 0 || headerSize > table.Length) throw new InvalidDataException("The FoxPro table header is damaged.");

        var encoding = FoxEncodings.Get(codePage ?? FoxEncodings.FromLanguageDriver(table[29]));
        var columns = ReadColumns(table, headerSize);
        if (!columns.Any(c => c.Name == "OBJTYPE") || !columns.Any(c => c.Name == "EXPR"))
            throw new InvalidDataException("This is a FoxPro table, but not a report: the OBJTYPE/EXPR columns are missing.");
        if (memo is null && columns.Any(c => c.Type == 'M'))
            throw new FileNotFoundException("The report's memo file (.frt) was not found next to the .frx. It holds all expressions and is required.");

        var records = new List<FrxRecord>();
        for (var i = 0; i < rowCount; i++)
        {
            var start = headerSize + (long)i * rowSize;
            if (start + rowSize > table.Length) throw new InvalidDataException($"The FoxPro table is truncated at row {i + 1}.");
            var row = table.AsSpan((int)start, rowSize);
            if (row[0] == (byte)'*') continue; // deleted

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
                fields[column.Name] = ReadValue(row.Slice(column.Offset, column.Length), column, memo);
            records.Add(new FrxRecord(fields, encoding));
        }
        return new FrxFile(records, IsUnicode: false);
    }

    private static List<Column> ReadColumns(byte[] table, int headerSize)
    {
        var columns = new List<Column>();
        var offset = 1; // byte 0 of each row is the deletion mark
        for (var p = 32; p + 32 <= headerSize && table[p] != 0x0D; p += 32)
        {
            var name = Encoding.ASCII.GetString(table, p, 11).Split('\0')[0].Trim();
            columns.Add(new Column(name, (char)table[p + 11], offset, table[p + 16]));
            offset += table[p + 16];
        }
        return columns;
    }

    private static string ReadValue(ReadOnlySpan<byte> bytes, Column column, byte[]? memo)
    {
        switch (column.Type)
        {
            case 'M' or 'G':
                return ReadMemo(memo!, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            case 'I':
                return BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture);
            case 'B':
                return BinaryPrimitives.ReadDoubleLittleEndian(bytes).ToString(CultureInfo.InvariantCulture);
            default:
                return Encoding.Latin1.GetString(bytes).TrimEnd(' ', '\0');
        }
    }

    private static string ReadMemo(byte[] memo, uint block)
    {
        if (block == 0) return "";
        int blockSize = BinaryPrimitives.ReadUInt16BigEndian(memo.AsSpan(6));
        if (blockSize == 0) blockSize = 1;
        var position = block * (long)blockSize;
        if (position + 8 > memo.Length) throw new InvalidDataException("The memo file (.frt) is truncated or does not belong to this .frx.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(memo.AsSpan((int)position + 4));
        if (position + 8 + length > memo.Length) throw new InvalidDataException("The memo file (.frt) is truncated or does not belong to this .frx.");
        return Encoding.Latin1.GetString(memo, (int)position + 8, (int)length);
    }
}
