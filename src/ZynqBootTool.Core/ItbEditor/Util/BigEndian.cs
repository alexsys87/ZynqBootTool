using System.Buffers.Binary;
using System.Text;

namespace ItbEditor.Core.Util;

/// <summary>Small helpers for big-endian encoding used by FDT and uImage formats.</summary>
public static class BigEndian
{
    public static uint ReadU32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    public static ulong ReadU64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));

    public static void WriteU32(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.Slice(offset, 4), value);

    public static void WriteU64(Span<byte> data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64BigEndian(data.Slice(offset, 8), value);

    public static byte[] U32(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    public static byte[] U64(ulong value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, value);
        return b;
    }

    public static byte[] Cells(params uint[] cells)
    {
        var b = new byte[cells.Length * 4];
        for (int i = 0; i < cells.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(i * 4), cells[i]);
        return b;
    }

    public static byte[] CString(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var b = new byte[bytes.Length + 1];
        bytes.CopyTo(b, 0);
        return b;
    }

    public static byte[] CStringList(IEnumerable<string> list)
    {
        using var ms = new MemoryStream();
        foreach (var s in list)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            ms.Write(bytes, 0, bytes.Length);
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    public static int Align(int value, int alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;

    public static long Align(long value, long alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;
}
