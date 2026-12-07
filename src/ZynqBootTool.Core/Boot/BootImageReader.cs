using System.Buffers.Binary;
using System.Text;

namespace ZynqBootTool.Core.Boot;

/// <summary>Raw view of a partition header as found in an image (for the details view).</summary>
public sealed record PartitionHeaderInfo(long HeaderOffset, IReadOnlyList<uint> Words, bool ChecksumValid);

/// <summary>Raw view of an image header.</summary>
public sealed record ImageHeaderInfo(long HeaderOffset, string Name, uint NextWord, uint PartitionHeaderWord, uint PartitionCount);

/// <summary>Everything <see cref="BootImageReader"/> found, including the raw tables.</summary>
public sealed record ReadResult(
    BootImage Image,
    bool ArchDetected,
    uint[] ImageHeaderTable,
    IReadOnlyList<ImageHeaderInfo> ImageHeaders,
    IReadOnlyList<PartitionHeaderInfo> PartitionHeaders);

/// <summary>Parses BOOT.BIN files made by bootgen or zynq-mkbootimage (Zynq-7000 and ZynqMP).</summary>
public static class BootImageReader
{
    private const int MaxHeaders = 1024;

    /// <summary>Quick check of the "width detection" and "XNLX" words.</summary>
    public static bool LooksLikeBootImage(ReadOnlySpan<byte> data) =>
        data.Length >= BootLayout.HeaderSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(data[0x20..]) == BootLayout.WidthDetect &&
        BinaryPrimitives.ReadUInt32LittleEndian(data[0x24..]) == BootLayout.ImageId;

    /// <summary>Guesses the architecture from the header and the image header table.</summary>
    public static BootArch DetectArch(ReadOnlySpan<byte> data)
    {
        int iht = (int)Word(data, BootHeader.OffImageHeaderTable);
        if (iht <= 0 || iht + 64 > data.Length)
        {
            iht = BootLayout.ImageHeaderTableOffset;
        }

        if (iht + 64 <= data.Length)
        {
            uint sum = 0;
            bool allFfTail = true;
            for (int i = 0; i < 15; i++)
            {
                sum += Word(data, iht + i * 4);
                if (i >= 5 && Word(data, iht + i * 4) != 0xFFFFFFFF)
                {
                    allFfTail = false;
                }
            }

            uint stored = Word(data, iht + 60);
            if (allFfTail && stored == 0xFFFFFFFF)
            {
                return BootArch.Zynq;
            }

            if (stored == ~sum)
            {
                return BootArch.ZynqMP;
            }
        }

        if (Word(data, 0) == BootLayout.A64JumpToSelf || Word(data, 0x6C) == BootLayout.ZynqMPPufShutter)
        {
            return BootArch.ZynqMP;
        }

        return BootArch.Zynq;
    }

    private static uint Word(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    public static ReadResult Read(byte[] data, BootArch? arch = null)
    {
        if (!LooksLikeBootImage(data))
        {
            throw new BootImageException("Not a Xilinx Zynq/ZynqMP boot image (no 0xAA995566 / \"XNLX\" at 0x20)");
        }

        var a = arch ?? DetectArch(data);
        var header = new BootHeader(data.AsSpan(0, BootLayout.HeaderSize).ToArray());
        var image = new BootImage(a, header);
        var warnings = image.Warnings;
        if (header.ComputeChecksum() != header.Checksum)
        {
            warnings.Add($"Boot header checksum mismatch: stored 0x{header.Checksum:X8}, computed 0x{header.ComputeChecksum():X8}.");
        }

        uint Word(long o) => o >= 0 && o + 4 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)o)) : 0;

        long ihtOff = header[BootHeader.OffImageHeaderTable];
        if (ihtOff == 0 || ihtOff + 64 > data.Length)
        {
            ihtOff = BootLayout.ImageHeaderTableOffset;
        }

        var iht = new uint[16];
        for (int i = 0; i < 16; i++)
        {
            iht[i] = Word(ihtOff + i * 4);
        }

        if (a == BootArch.ZynqMP)
        {
            image.BootDevice = iht[5];
            if (BootImageWriter.Checksum(iht.AsSpan(0, 15)) != iht[15])
            {
                warnings.Add("Image header table checksum mismatch.");
            }
        }

        // Image headers (linked list).
        var imageHeaders = new List<ImageHeaderInfo>();
        var nameByOffset = new Dictionary<long, string>();
        var firstPartitionOfImage = new HashSet<long>();
        var visited = new HashSet<long>();
        long ih = iht[3] * 4L;
        while (ih > 0 && ih + 16 <= data.Length && visited.Add(ih) && imageHeaders.Count < MaxHeaders)
        {
            string name = DecodeName(data, ih + 16);
            var info = new ImageHeaderInfo(ih, name, Word(ih), Word(ih + 4), Word(ih + 12));
            imageHeaders.Add(info);
            nameByOffset[ih] = name;
            firstPartitionOfImage.Add(info.PartitionHeaderWord * 4L);
            ih = info.NextWord * 4L;
        }

        // Partition headers: consecutive, terminated by an empty header (what the FSBL does).
        long pht = iht[2] * 4L;
        if (pht == 0 || pht + 64 > data.Length)
        {
            pht = header[BootHeader.OffPartitionHeaderTable];
        }

        var partitionHeaders = new List<PartitionHeaderInfo>();
        for (long at = pht; at + 64 <= data.Length && partitionHeaders.Count < MaxHeaders; at += 64)
        {
            var w = new uint[16];
            bool empty = true;
            for (int i = 0; i < 16; i++)
            {
                w[i] = Word(at + i * 4);
                if (i < 15 && w[i] != 0)
                {
                    empty = false;
                }
            }

            if (empty || (w[0] == 0xFFFFFFFF && w[1] == 0xFFFFFFFF && w[2] == 0xFFFFFFFF))
            {
                break;
            }

            bool ok = BootImageWriter.Checksum(w.AsSpan(0, 15)) == w[15];
            partitionHeaders.Add(new PartitionHeaderInfo(at, w, ok));
            if (!ok)
            {
                warnings.Add($"Partition header at 0x{at:X} has a wrong checksum.");
            }
        }

        if (iht[1] != partitionHeaders.Count && iht[1] != imageHeaders.Count)
        {
            warnings.Add($"Image header table counts {iht[1]} entries, found {partitionHeaders.Count} partition headers.");
        }

        // Partitions.
        long prevEnd = -1;
        long ourDataStart = pht + 64L * (Math.Max(partitionHeaders.Count, BootLayout.ReservedPartitionHeaders(a)) + 1);
        bool bootFound = false;
        string? prevName = null;
        foreach (var ph in partitionHeaders)
        {
            var w = ph.Words;
            uint pd = w[0], ed = w[1], total = w[2];
            ulong load, exec;
            uint dataWord, attributes, checksumOff, ihWord, acOff;
            if (a == BootArch.Zynq)
            {
                load = w[3];
                exec = w[4];
                dataWord = w[5];
                attributes = w[6];
                checksumOff = w[8];
                ihWord = w[9];
                acOff = w[10];
            }
            else
            {
                exec = w[4] | ((ulong)w[5] << 32);
                load = w[6] | ((ulong)w[7] << 32);
                dataWord = w[8];
                attributes = w[9];
                checksumOff = w[11];
                ihWord = w[12];
                acOff = w[13];
            }

            long pos = dataWord * 4L;
            long len = total * 4L;
            if (pos < 0 || pos >= data.Length)
            {
                throw new BootImageException($"Partition header at 0x{ph.HeaderOffset:X} points outside the file (0x{pos:X})");
            }

            if (pos + len > data.Length)
            {
                warnings.Add($"Partition at 0x{pos:X} is truncated: 0x{len:X} bytes declared, 0x{data.Length - pos:X} present.");
                len = data.Length - pos;
            }

            string name = nameByOffset.TryGetValue(ihWord * 4L, out var n) ? n : $"partition{image.Partitions.Count}";
            var p = new BootPartition
            {
                ImageName = name,
                LoadAddress = load,
                ExecAddress = exec,
                Attributes = attributes,
                ChecksumOffset = checksumOff,
                AuthCertOffset = acOff,
                SourcePosition = pos,
                StartsImage = firstPartitionOfImage.Contains(ph.HeaderOffset) || name != prevName,
            };
            prevName = name;

            bool secure = PartitionAttributes.IsAuthenticated(attributes) || PartitionAttributes.IsEncrypted(a, attributes)
                || pd != ed || ed != total || (header.KeySource != 0 && pos == header.SourceOffset);
            var bytes = data.AsSpan((int)pos, (int)len).ToArray();
            if (!bootFound && header.SourceOffset != 0 && pos == header.SourceOffset)
            {
                bootFound = true;
                p.IsBootloader = true;
            }

            if (secure)
            {
                p.Raw = new StoredLengths(pd, ed, total);
                p.Data = bytes;
                if (p.IsBootloader)
                {
                    image.RawBootLengths = new RawBootLengths(header[0x34], header[0x38], header[0x3C], header[0x40]);
                }
            }
            else if (p.IsBootloader && a == BootArch.ZynqMP)
            {
                int pmuLen = (int)header[BootHeader.OffLength34];
                int fsblLen = (int)header[BootHeader.OffWord3C];
                int fsblStart = (int)BootLayout.Align(pmuLen, 4);
                if (fsblLen > 0 && fsblStart + fsblLen > bytes.Length && fsblStart + fsblLen <= bytes.Length + 8)
                {
                    // zynq-mkbootimage rounds the FSBL length up to 8 bytes past the partition end.
                    fsblLen = bytes.Length - fsblStart;
                }
                if (pmuLen < 0 || fsblLen <= 0 || fsblStart + fsblLen > bytes.Length)
                {
                    warnings.Add("Boot header lengths don't match the bootloader partition; PMU firmware is kept inside the partition.");
                    p.Data = bytes;
                }
                else
                {
                    if (pmuLen > 0)
                    {
                        image.PmuFirmware = bytes.AsSpan(0, pmuLen).ToArray();
                    }

                    p.Data = bytes.AsSpan(fsblStart, fsblLen).ToArray();
                }
            }
            else if (a == BootArch.Zynq && PartitionAttributes.GetDestinationDevice(a, attributes) != DestinationDevice.PL)
            {
                int head = (int)PartitionAttributes.Get(attributes, PartitionAttributes.ZynqHeadAlignShift, 3);
                int tail = (int)PartitionAttributes.Get(attributes, PartitionAttributes.ZynqTailAlignShift, 3);
                // bootgen pads with zeros; zynq-mkbootimage uses these bits for other purposes. Strip only zero padding,
                // so data is never lost.
                if (head + tail >= bytes.Length || !IsZero(bytes.AsSpan(0, head)) || !IsZero(bytes.AsSpan(bytes.Length - tail)))
                {
                    head = tail = 0;
                }

                p.Data = bytes.AsSpan(head, bytes.Length - head - tail).ToArray();
            }
            else
            {
                p.Data = bytes;
            }

            // Keep gaps: a partition placed further than where it would follow the previous one has a fixed offset.
            long natural = prevEnd < 0 ? ourDataStart : BootLayout.Align(prevEnd, BootLayout.Alignment);
            if (pos > natural)
            {
                p.Offset = pos;
            }

            prevEnd = pos + len;
            image.Partitions.Add(p);
        }

        if (!bootFound && header.SourceOffset != 0)
        {
            warnings.Add($"No partition starts at the boot header source offset 0x{header.SourceOffset:X}.");
        }

        if (image.UsesSecurity)
        {
            warnings.Add("The image uses encryption or authentication: such partitions are kept as raw data.");
        }

        return new ReadResult(image, arch is null, iht, imageHeaders, partitionHeaders);
    }

    private static bool IsZero(ReadOnlySpan<byte> span) => span.IndexOfAnyExcept((byte)0) < 0;

    /// <summary>Decodes an image name stored as big-endian 32-bit words, up to the zero word.</summary>
    public static string DecodeName(byte[] data, long offset)
    {
        var bytes = new List<byte>();
        for (long o = offset; o + 4 <= data.Length && o < offset + 256; o += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)o));
            if (word == 0 || word == 0xFFFFFFFF)
            {
                break;
            }

            for (int k = 3; k >= 0; k--)
            {
                byte b = data[o + k];
                if (b != 0)
                {
                    bytes.Add(b);
                }
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
