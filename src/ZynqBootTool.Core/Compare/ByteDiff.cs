using System.Globalization;
using System.Text;

namespace ZynqBootTool.Core.Compare;

/// <summary>A run of differing bytes. Past the end of the shorter array every byte counts as different.</summary>
public readonly record struct ByteRange(long Offset, long Length);

/// <summary>Byte comparison of two blobs and a hex dump of the rows that differ.</summary>
public static class ByteDiff
{
    private const int RowBytes = 16;

    /// <summary>Number of differing bytes, including the length difference.</summary>
    public static long Count(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int common = Math.Min(left.Length, right.Length);
        long count = Math.Abs((long)left.Length - right.Length);
        int i = 0;
        while (i < common)
        {
            int same = left[i..common].CommonPrefixLength(right[i..common]);
            i += same;
            if (i < common)
            {
                count++;
                i++;
            }
        }

        return count;
    }

    /// <summary>Differing runs; runs closer than <paramref name="mergeGap"/> bytes are joined. At most <paramref name="limit"/> runs.</summary>
    public static IReadOnlyList<ByteRange> Ranges(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int mergeGap = 0, int limit = int.MaxValue)
    {
        var ranges = new List<ByteRange>();
        int common = Math.Min(left.Length, right.Length);
        int i = 0;
        long start = -1, end = -1;
        while (i < common && ranges.Count < limit)
        {
            i += left[i..common].CommonPrefixLength(right[i..common]);
            if (i >= common)
            {
                break;
            }

            int j = i;
            while (j < common && left[j] != right[j])
            {
                j++;
            }

            if (start >= 0 && i - end <= mergeGap)
            {
                end = j;
            }
            else
            {
                if (start >= 0)
                {
                    ranges.Add(new ByteRange(start, end - start));
                }

                start = i;
                end = j;
            }

            i = j;
        }

        if (left.Length != right.Length)
        {
            long tail = Math.Max(left.Length, right.Length);
            if (start >= 0 && common - end <= mergeGap)
            {
                end = tail;
            }
            else
            {
                if (start >= 0)
                {
                    ranges.Add(new ByteRange(start, end - start));
                }

                start = common;
                end = tail;
            }
        }

        if (start >= 0 && ranges.Count < limit)
        {
            ranges.Add(new ByteRange(start, end - start));
        }

        return ranges;
    }

    /// <summary>
    /// Hex dump of the 16-byte rows that differ, with one unchanged row of context around them:
    /// "-" the left bytes, "+" the right bytes, "^^" under each differing byte. Empty when equal.
    /// </summary>
    public static string HexDump(byte[] left, byte[] right, int maxRows = 512, long baseOffset = 0)
    {
        int rows = (Math.Max(left.Length, right.Length) + RowBytes - 1) / RowBytes;
        var differs = new bool[rows];
        bool any = false;
        foreach (var r in Ranges(left, right))
        {
            for (long row = r.Offset / RowBytes; row <= (r.Offset + r.Length - 1) / RowBytes && row < rows; row++)
            {
                differs[row] = true;
                any = true;
            }
        }

        if (!any)
        {
            return "";
        }

        var sb = new StringBuilder();
        int printed = 0;
        int last = -2;
        for (int row = 0; row < rows; row++)
        {
            bool context = !differs[row] && ((row > 0 && differs[row - 1]) || (row + 1 < rows && differs[row + 1]));
            if (!differs[row] && !context)
            {
                continue;
            }

            if (printed >= maxRows)
            {
                int left2 = differs.Skip(row).Count(d => d);
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"… {left2} more differing row(s)\n"));
                break;
            }

            if (last >= 0 && row != last + 1)
            {
                sb.Append("…\n");
            }

            long offset = baseOffset + ((long)row * RowBytes);
            if (context)
            {
                sb.Append(' ').Append(Row(offset, left, row)).Append('\n');
            }
            else
            {
                sb.Append('-').Append(Row(offset, left, row)).Append('\n');
                sb.Append('+').Append(Row(offset, right, row)).Append('\n');
                sb.Append(' ').Append(Markers(left, right, row)).Append('\n');
            }

            printed++;
            last = row;
        }

        return sb.ToString();
    }

    private static string Row(long offset, byte[] data, int row)
    {
        var sb = new StringBuilder();
        sb.Append(offset.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");
        var ascii = new StringBuilder();
        for (int i = 0; i < RowBytes; i++)
        {
            int at = (row * RowBytes) + i;
            if (i == 8)
            {
                sb.Append(' ');
            }

            if (at < data.Length)
            {
                byte b = data[at];
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                ascii.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }
            else
            {
                sb.Append("   ");
            }
        }

        return sb.Append(" |").Append(ascii).Append('|').ToString();
    }

    private static string Markers(byte[] left, byte[] right, int row)
    {
        var sb = new StringBuilder(new string(' ', 10));
        for (int i = 0; i < RowBytes; i++)
        {
            int at = (row * RowBytes) + i;
            if (i == 8)
            {
                sb.Append(' ');
            }

            bool diff = at < left.Length != at < right.Length || (at < left.Length && left[at] != right[at]);
            sb.Append(diff ? "^^ " : "   ");
        }

        return sb.ToString().TrimEnd();
    }
}
