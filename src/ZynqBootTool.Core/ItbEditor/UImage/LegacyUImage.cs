using System.Text;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.UImage;

/// <summary>Legacy U-Boot image ("uImage", 64-byte header with magic 0x27051956).</summary>
public sealed class LegacyUImage
{
    public const uint Magic = 0x27051956;
    public const int HeaderSize = 64;
    public const int TypeMulti = 4;
    public const int TypeScript = 6;

    public uint Timestamp { get; set; }
    public uint LoadAddress { get; set; }
    public uint EntryPoint { get; set; }
    public byte Os { get; set; } = 5;          // linux
    public byte Arch { get; set; } = 2;        // arm
    public byte Type { get; set; } = 2;        // kernel
    public byte Compression { get; set; }      // none
    public string Name { get; set; } = "";
    public byte[] Data { get; set; } = [];

    /// <summary>Values found when parsing (for display/verification).</summary>
    public uint StoredHeaderCrc { get; private set; }
    public uint StoredDataCrc { get; private set; }
    public uint StoredDataSize { get; private set; }
    public bool HeaderCrcValid { get; private set; } = true;
    public bool DataCrcValid { get; private set; } = true;
    public bool Truncated { get; private set; }

    public static bool IsLegacy(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BigEndian.ReadU32(data, 0) == Magic;

    public static LegacyUImage Parse(byte[] blob)
    {
        if (!IsLegacy(blob)) throw new InvalidDataException("Not a legacy uImage (bad magic)");
        var img = new LegacyUImage
        {
            StoredHeaderCrc = BigEndian.ReadU32(blob, 4),
            Timestamp = BigEndian.ReadU32(blob, 8),
            StoredDataSize = BigEndian.ReadU32(blob, 12),
            LoadAddress = BigEndian.ReadU32(blob, 16),
            EntryPoint = BigEndian.ReadU32(blob, 20),
            StoredDataCrc = BigEndian.ReadU32(blob, 24),
            Os = blob[28],
            Arch = blob[29],
            Type = blob[30],
            Compression = blob[31],
        };
        int nameLen = Array.IndexOf(blob, (byte)0, 32, 32);
        img.Name = Encoding.ASCII.GetString(blob, 32, (nameLen < 0 ? 64 : nameLen) - 32);

        var header = blob.AsSpan(0, HeaderSize).ToArray();
        BigEndian.WriteU32(header, 4, 0);
        img.HeaderCrcValid = Crc32.Compute(header) == img.StoredHeaderCrc;

        long available = blob.Length - HeaderSize;
        long size = Math.Min(img.StoredDataSize, available);
        img.Truncated = size < img.StoredDataSize;
        img.Data = blob.AsSpan(HeaderSize, (int)size).ToArray();
        img.DataCrcValid = !img.Truncated && Crc32.Compute(img.Data) == img.StoredDataCrc;
        return img;
    }

    public string OsName => UbootTables.NameOf(UbootTables.Os, Os);
    public string ArchName => UbootTables.NameOf(UbootTables.Arch, Arch);
    public string TypeName => UbootTables.NameOf(UbootTables.Type, Type);
    public string CompressionName => UbootTables.NameOf(UbootTables.Compression, Compression);

    public bool IsMulti => Type is TypeMulti or TypeScript;

    /// <summary>Splits a multi-file (or script) image into its parts.</summary>
    public List<byte[]> GetParts()
    {
        if (!IsMulti) return [Data];
        var sizes = new List<uint>();
        int p = 0;
        while (p + 4 <= Data.Length)
        {
            uint s = BigEndian.ReadU32(Data, p);
            p += 4;
            if (s == 0) break;
            sizes.Add(s);
        }
        var parts = new List<byte[]>();
        long pos = p;
        foreach (var s in sizes)
        {
            // truncated or corrupt images: keep whatever is available instead of throwing
            int start = (int)Math.Min(pos, Data.Length);
            int len = (int)Math.Min(s, (uint)(Data.Length - start));
            parts.Add(Data.AsSpan(start, len).ToArray());
            pos += BigEndian.Align((long)s, 4);
        }
        return parts;
    }

    /// <summary>Builds the payload of a multi-file image from its parts.</summary>
    public static byte[] BuildMultiData(IReadOnlyList<byte[]> parts)
    {
        var ms = new MemoryStream();
        foreach (var part in parts) ms.Write(BigEndian.U32((uint)part.Length));
        ms.Write(BigEndian.U32(0));
        for (int i = 0; i < parts.Count; i++)
        {
            ms.Write(parts[i]);
            if (i < parts.Count - 1)
                while (ms.Length % 4 != 0) ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    /// <summary>Serializes the image (recomputing size and both CRCs).</summary>
    public byte[] Build()
    {
        var blob = new byte[HeaderSize + Data.Length];
        BigEndian.WriteU32(blob, 0, Magic);
        BigEndian.WriteU32(blob, 8, Timestamp);
        BigEndian.WriteU32(blob, 12, (uint)Data.Length);
        BigEndian.WriteU32(blob, 16, LoadAddress);
        BigEndian.WriteU32(blob, 20, EntryPoint);
        BigEndian.WriteU32(blob, 24, Crc32.Compute(Data));
        blob[28] = Os;
        blob[29] = Arch;
        blob[30] = Type;
        blob[31] = Compression;
        var name = Encoding.ASCII.GetBytes(Name);
        Array.Copy(name, 0, blob, 32, Math.Min(name.Length, 31));
        BigEndian.WriteU32(blob, 4, Crc32.Compute(blob.AsSpan(0, HeaderSize)));
        Data.CopyTo(blob, HeaderSize);
        return blob;
    }

    public string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Image Name:   {Name}");
        sb.AppendLine($"Created:      {DateTimeOffset.FromUnixTimeSeconds(Timestamp).UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Image Type:   {ArchName} {OsName} {TypeName} ({CompressionName})");
        sb.AppendLine($"Data Size:    {Hex.Size(StoredDataSize)}");
        sb.AppendLine($"Load Address: {LoadAddress:x8}");
        sb.AppendLine($"Entry Point:  {EntryPoint:x8}");
        sb.AppendLine($"Header CRC:   0x{StoredHeaderCrc:x8} {(HeaderCrcValid ? "OK" : "BAD")}");
        sb.AppendLine($"Data CRC:     0x{StoredDataCrc:x8} {(DataCrcValid ? "OK" : Truncated ? "TRUNCATED" : "BAD")}");
        if (IsMulti)
        {
            sb.AppendLine("Contents:");
            int i = 0;
            foreach (var part in GetParts()) sb.AppendLine($"   Image {i++}: {Hex.Size(part.Length)}");
        }
        return sb.ToString();
    }
}
