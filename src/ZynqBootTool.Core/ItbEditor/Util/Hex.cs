using System.Text;

namespace ItbEditor.Core.Util;

public static class Hex
{
    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();

    /// <summary>Classic 16-bytes-per-line hex dump with ASCII column.</summary>
    public static string Dump(ReadOnlySpan<byte> data, long baseOffset = 0, int maxBytes = int.MaxValue)
    {
        int len = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(len / 16 * 80 + 80);
        for (int off = 0; off < len; off += 16)
        {
            sb.Append((baseOffset + off).ToString("X8")).Append("  ");
            int n = Math.Min(16, len - off);
            for (int i = 0; i < 16; i++)
            {
                if (i < n) sb.Append(data[off + i].ToString("X2")).Append(' ');
                else sb.Append("   ");
                if (i == 7) sb.Append(' ');
            }
            sb.Append(" |");
            for (int i = 0; i < n; i++)
            {
                byte c = data[off + i];
                sb.Append(c >= 0x20 && c < 0x7f ? (char)c : '.');
            }
            sb.Append("|\n");
        }
        return sb.ToString();
    }

    /// <summary>Formats a byte count as human readable text (B, KiB, MiB, GiB).</summary>
    public static string Size(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes;
        string[] units = ["KiB", "MiB", "GiB"];
        int u = -1;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]} ({bytes:N0} B)";
    }

    /// <summary>Parses "0x1234", "1234h", decimal or octal (leading 0) numbers.</summary>
    public static bool TryParseNumber(string? text, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().Replace("_", "");
        try
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                value = Convert.ToUInt64(s[2..], 16);
            else if (s.EndsWith('h') || s.EndsWith('H'))
                value = Convert.ToUInt64(s[..^1], 16);
            else if (s.Length > 1 && s[0] == '0')
                value = Convert.ToUInt64(s, 8);
            else
                value = ulong.Parse(s);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
