using System.Security.Cryptography;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fit;

/// <summary>CRC32 (IEEE 802.3 / zlib polynomial), as used by U-Boot.</summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data, uint seed = 0)
    {
        uint crc = ~seed;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xff] ^ (crc >> 8);
        return ~crc;
    }
}

/// <summary>CRC16-CCITT (poly 0x1021, init 0, MSB first), as used by U-Boot "crc16-ccitt".</summary>
public static class Crc16Ccitt
{
    public static ushort Compute(ReadOnlySpan<byte> data, ushort seed = 0)
    {
        ushort crc = seed;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }
}

/// <summary>Computes FIT hash node values.</summary>
public static class FitHash
{
    public static bool IsSupported(string algo) => UbootTables.HashAlgorithms.Contains(algo.ToLowerInvariant());

    /// <summary>Computes the digest for a FIT "algo" name. Returns null for unsupported algorithms.</summary>
    public static byte[]? Compute(string algo, ReadOnlySpan<byte> data)
    {
        switch (algo.ToLowerInvariant())
        {
            case "crc32":
                return BigEndian.U32(Crc32.Compute(data));
            case "crc16-ccitt":
            {
                ushort v = Crc16Ccitt.Compute(data);
                return [(byte)(v >> 8), (byte)v];
            }
            case "md5":
                return MD5.HashData(data);
            case "sha1":
                return SHA1.HashData(data);
            case "sha256":
                return SHA256.HashData(data);
            case "sha384":
                return SHA384.HashData(data);
            case "sha512":
                return SHA512.HashData(data);
            default:
                return null;
        }
    }
}
