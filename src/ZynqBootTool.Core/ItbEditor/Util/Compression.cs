using System.Buffers.Binary;
using System.IO.Compression;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Compressors.ZStandard;
using SharpCompressionMode = SharpCompress.Compressors.CompressionMode;

namespace ItbEditor.Core.Util;

/// <summary>
/// Compression of FIT / uImage data in the formats U-Boot decompresses:
/// gzip, lzma ("lzma alone", 13-byte header), lz4 (frame format with independent blocks),
/// zstd and bzip2. All codecs are managed code (no native libraries).
/// </summary>
public static class Compression
{
    /// <summary>Compression names handled by <see cref="Compress"/> and <see cref="Decompress"/> ("none" included).</summary>
    public static readonly IReadOnlyList<string> Supported = ["none", "gzip", "lzma", "lz4", "zstd", "bzip2"];

    private const uint Lz4FrameMagic = 0x184D2204;
    private const uint Lz4LegacyMagic = 0x184C2102;
    private const int Lz4LegacyBlockSize = 8 << 20;

    public static bool IsGzip(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0x1f && data[1] == 0x8b && data[2] == 8;

    /// <summary>
    /// Recognizes compressed data by its signature. Returns the FIT compression name
    /// ("gzip", "lzma", "lz4", "zstd", "bzip2") or null when the data does not look compressed.
    /// </summary>
    public static string? Detect(ReadOnlySpan<byte> data)
    {
        if (IsGzip(data)) return "gzip";
        if (data.Length >= 4)
        {
            uint le = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (le == 0xFD2FB528) return "zstd";
            if (le is Lz4FrameMagic or Lz4LegacyMagic) return "lz4";
        }
        if (data.Length >= 4 && data[0] == 'B' && data[1] == 'Z' && data[2] == 'h' && data[3] is >= (byte)'1' and <= (byte)'9') return "bzip2";
        // lzma alone: the usual properties byte (lc=3, lp=0, pb=2) followed by a plausible dictionary size
        if (data.Length >= 13 && data[0] == 0x5d && BinaryPrimitives.ReadUInt32LittleEndian(data[1..]) is >= 4096u and <= 1u << 30)
            return "lzma";
        return null;
    }

    /// <summary>True if the FIT/uImage compression name can be handled natively.</summary>
    public static bool CanHandle(string? compression) =>
        string.IsNullOrEmpty(compression) || Supported.Contains(compression);

    public static byte[] Decompress(string? compression, byte[] data) => compression switch
    {
        null or "" or "none" => data,
        "gzip" => GzipDecompress(data),
        "lzma" => LzmaDecompress(data),
        "lz4" => Lz4Decompress(data),
        "zstd" => ZstdDecompress(data),
        "bzip2" => Bzip2Decompress(data),
        _ => throw new NotSupportedException($"Compression '{compression}' is not supported"),
    };

    public static byte[] Compress(string? compression, byte[] data) => compression switch
    {
        null or "" or "none" => data,
        "gzip" => GzipCompress(data),
        "lzma" => LzmaCompress(data),
        "lz4" => Lz4Compress(data),
        "zstd" => ZstdCompress(data),
        "bzip2" => Bzip2Compress(data),
        _ => throw new NotSupportedException($"Compression '{compression}' is not supported"),
    };

    // ------------------------------------------------------------------ gzip

    public static byte[] GzipCompress(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    public static byte[] GzipDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        return ReadAll(gz);
    }

    // ------------------------------------------------------------------ lzma

    /// <summary>"lzma alone" (as written by "lzma"/"xz --format=lzma"), with the uncompressed size in the header.</summary>
    public static byte[] LzmaCompress(byte[] data)
    {
        using var body = new MemoryStream();
        byte[] properties;
        // known size and no end marker: what U-Boot's lzmaBuffToBuffDecompress expects
        using (var lzma = LzmaStream.Create(new LzmaEncoderProperties(eos: false, dictionary: 1 << 23), false, body))
        {
            lzma.Write(data);
            properties = lzma.Properties;
        }
        var result = new byte[13 + body.Length];
        properties.CopyTo(result, 0);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(5), data.Length);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(result.AsSpan(13));
        return result;
    }

    public static byte[] LzmaDecompress(byte[] data)
    {
        if (data.Length < 13) throw new InvalidDataException("LZMA data is shorter than its 13-byte header");
        long size = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(5));
        // -1 = unknown size, the stream ends with an end marker
        if (size < -1 || size > int.MaxValue) throw new InvalidDataException($"Invalid LZMA uncompressed size {size}");
        if (size == 0) return []; // the managed decoder rejects an empty stream that xz accepts
        using var input = new MemoryStream(data, 13, data.Length - 13);
        using var lzma = LzmaStream.Create(data[..5], input, data.Length - 13, size, false);
        var result = ReadAll(lzma);
        if (size >= 0 && result.Length != size)
            throw new InvalidDataException($"LZMA data is truncated ({result.Length} of {size} bytes)");
        return result;
    }

    // ------------------------------------------------------------------ lz4

    /// <summary>
    /// LZ4 frame format with independent blocks and no content checksum: U-Boot's decompressor
    /// (lib/lz4_wrapper.c) rejects linked blocks.
    /// </summary>
    public static byte[] Lz4Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        var settings = new LZ4EncoderSettings
        {
            ChainBlocks = false,
            BlockSize = 4 << 20,
            CompressionLevel = LZ4Level.L12_MAX,
            ContentChecksum = false,
            BlockChecksum = false,
        };
        using (var lz4 = LZ4Stream.Encode(ms, settings, leaveOpen: true))
            lz4.Write(data);
        return ms.ToArray();
    }

    /// <summary>Frame format, or the legacy format of "lz4 -l" (used for the Linux Image.lz4).</summary>
    public static byte[] Lz4Decompress(byte[] data)
    {
        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == Lz4LegacyMagic)
            return Lz4LegacyDecompress(data);
        using var input = new MemoryStream(data);
        using var lz4 = LZ4Stream.Decode(input);
        return ReadAll(lz4);
    }

    private static byte[] Lz4LegacyDecompress(byte[] data)
    {
        using var output = new MemoryStream();
        var block = new byte[Lz4LegacyBlockSize];
        int pos = 4;
        while (pos + 4 <= data.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            pos += 4;
            if (size == Lz4LegacyMagic) continue; // concatenated streams
            // the kernel appends the uncompressed size as the last 4 bytes
            if (pos == data.Length) break;
            if (size > data.Length - pos) throw new InvalidDataException("LZ4 legacy block exceeds the data");
            int n = LZ4Codec.Decode(data.AsSpan(pos, (int)size), block);
            if (n < 0) throw new InvalidDataException("Corrupt LZ4 legacy block");
            output.Write(block, 0, n);
            pos += (int)size;
        }
        return output.ToArray();
    }

    // ------------------------------------------------------------------ zstd

    public static byte[] ZstdCompress(byte[] data)
    {
        using var compressor = new Compressor(19);
        return compressor.Wrap(data).ToArray();
    }

    public static byte[] ZstdDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var zstd = new DecompressionStream(input);
        return ReadAll(zstd);
    }

    // ------------------------------------------------------------------ bzip2

    public static byte[] Bzip2Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var bz = BZip2Stream.Create(ms, SharpCompressionMode.Compress, false, leaveOpen: true, false))
            bz.Write(data);
        return ms.ToArray();
    }

    public static byte[] Bzip2Decompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var bz = BZip2Stream.Create(input, SharpCompressionMode.Decompress, true, false, false);
        return ReadAll(bz);
    }

    private static byte[] ReadAll(Stream s)
    {
        using var output = new MemoryStream();
        s.CopyTo(output);
        return output.ToArray();
    }
}
