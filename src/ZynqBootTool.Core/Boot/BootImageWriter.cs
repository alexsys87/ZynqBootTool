using System.Buffers.Binary;
using System.Text;

namespace ZynqBootTool.Core.Boot;

/// <summary>Where something ended up in a written image.</summary>
public sealed record LayoutRegion(string Name, long Offset, long Length);

/// <summary>Result of <see cref="BootImageWriter.Write"/>.</summary>
public sealed record WriteResult(byte[] Bytes, IReadOnlyList<LayoutRegion> Layout, IReadOnlyList<string> Warnings);

/// <summary>
/// Serializes a <see cref="BootImage"/> with the same layout bootgen uses: boot header, image header table at 0x8C0,
/// image headers from 0x900 with room for 14 (Zynq) or 32 (ZynqMP) images, partition headers with a null terminator
/// and room for 41/91 headers, then the partitions, each on a 64-byte boundary, gaps filled with 0xFF.
/// </summary>
public static class BootImageWriter
{
    private sealed class Placed
    {
        public required BootPartition Partition { get; init; }
        public required byte[] Bytes { get; init; }
        public required uint Attributes { get; init; }
        public required StoredLengths Lengths { get; init; }
        public long Position { get; set; }
        public int ImageIndex { get; set; }
        public bool FirstInImage { get; set; }
        public int PartitionsInImage { get; set; }
    }

    private sealed record Plan(
        IReadOnlyList<(string Name, IReadOnlyList<BootPartition> Partitions)> Images,
        List<Placed> Placed,
        long ImageHeaderStart,
        long PartitionHeaderStart,
        long NullHeader,
        long DataStart,
        long Total);

    /// <summary>Byte offset of every partition (in <see cref="BootImage.Partitions"/> order) and the image size,
    /// without building the image. Throws <see cref="BootImageException"/> for an invalid model.</summary>
    public static (IReadOnlyList<long> Positions, long Size) ComputeLayout(BootImage image)
    {
        var plan = MakePlan(image);
        return (plan.Placed.Select(p => p.Position).ToList(), plan.Total);
    }

    private static Plan MakePlan(BootImage image)
    {
        var arch = image.Arch;
        Validate(image);

        var images = image.GetImages();
        int nImages = images.Count;
        int nParts = image.Partitions.Count;

        long ihStart = BootLayout.FirstImageHeaderOffset;
        long phtStart = ihStart + (long)BootLayout.ImageHeaderSize * Math.Max(nImages, BootLayout.ReservedImageHeaders(arch));
        long nullHeader = phtStart + (long)BootLayout.PartitionHeaderSize * nParts;
        long dataStart = phtStart + (long)BootLayout.PartitionHeaderSize * (Math.Max(nParts, BootLayout.ReservedPartitionHeaders(arch)) + 1);

        var placed = new List<Placed>();
        for (int i = 0; i < nImages; i++)
        {
            var parts = images[i].Partitions;
            for (int j = 0; j < parts.Count; j++)
            {
                var pl = Prepare(image, parts[j]);
                pl.ImageIndex = i;
                pl.FirstInImage = j == 0;
                pl.PartitionsInImage = parts.Count;
                placed.Add(pl);
            }
        }

        long running = dataStart;
        foreach (var pl in placed)
        {
            long aligned = BootLayout.Align(running, BootLayout.Alignment);
            if (pl.Partition.Offset is long fixedOffset)
            {
                if (fixedOffset < aligned)
                {
                    throw new BootImageException(
                        $"Partition '{pl.Partition.ImageName}' at offset 0x{fixedOffset:X} overlaps the previous data ending at 0x{running:X}");
                }

                if (fixedOffset % 4 != 0)
                {
                    throw new BootImageException($"Offset 0x{fixedOffset:X} of '{pl.Partition.ImageName}' is not word aligned");
                }

                pl.Position = fixedOffset;
            }
            else
            {
                pl.Position = aligned;
            }

            running = pl.Position + pl.Bytes.Length;
        }

        long total = placed.Count > 0 ? running : dataStart;
        if (total > int.MaxValue)
        {
            throw new BootImageException("Boot image is larger than 2 GB");
        }

        return new Plan(images, placed, ihStart, phtStart, nullHeader, dataStart, total);
    }

    public static WriteResult Write(BootImage image)
    {
        var arch = image.Arch;
        var warnings = new List<string>();
        var plan = MakePlan(image);
        var images = plan.Images;
        var placed = plan.Placed;
        int nImages = images.Count;
        int nParts = placed.Count;
        long ihStart = plan.ImageHeaderStart;
        long phtStart = plan.PartitionHeaderStart;
        long nullHeader = plan.NullHeader;
        long dataStart = plan.DataStart;
        long total = plan.Total;

        var buf = new byte[total];
        buf.AsSpan().Fill(0xFF);
        var layout = new List<LayoutRegion>
        {
            new("Boot header", 0, BootLayout.HeaderSize),
            new("Image header table", BootLayout.ImageHeaderTableOffset, 64),
            new("Image headers", ihStart, phtStart - ihStart),
            new("Partition headers", phtStart, dataStart - phtStart),
        };

        // Boot header.
        var h = image.Header.Clone();
        var boot = placed.FirstOrDefault(p => p.Partition.IsBootloader);
        if (boot is not null)
        {
            var bp = boot.Partition;
            h[BootHeader.OffSourceOffset] = (uint)boot.Position;
            var rl = bp.IsRaw ? image.RawBootLengths : null;
            if (arch == BootArch.Zynq)
            {
                uint len = (uint)(bp.IsRaw ? boot.Bytes.Length : bp.Data.Length);
                h[BootHeader.OffLength34] = rl?.Word34 ?? len;
                h[BootHeader.OffWord38] = (uint)bp.LoadAddress;
                h[BootHeader.OffWord3C] = (uint)bp.ExecAddress;
                h[BootHeader.OffTotalLength40] = rl?.Word40 ?? len;
            }
            else
            {
                uint pmu = (uint)(image.PmuFirmware?.Length ?? 0);
                uint fsbl = (uint)(bp.IsRaw ? boot.Bytes.Length : bp.Data.Length);
                h[BootHeader.OffWord2C] = (uint)bp.ExecAddress;
                h[BootHeader.OffLength34] = rl?.Word34 ?? pmu;
                h[BootHeader.OffWord38] = rl?.Word38 ?? pmu;
                h[BootHeader.OffWord3C] = rl?.Word3C ?? fsbl;
                h[BootHeader.OffTotalLength40] = rl?.Word40 ?? fsbl;
            }
        }
        else
        {
            for (int o = BootHeader.OffSourceOffset; o <= BootHeader.OffTotalLength40; o += 4)
            {
                if (arch == BootArch.Zynq || o != BootHeader.OffWord2C)
                {
                    h[o] = 0;
                }
            }
        }

        h[BootHeader.OffImageHeaderTable] = BootLayout.ImageHeaderTableOffset;
        h[BootHeader.OffPartitionHeaderTable] = (uint)phtStart;
        h.UpdateChecksum();
        h.ToArray().CopyTo(buf, 0);

        // Image header table.
        var iht = new uint[16];
        iht[0] = BootLayout.TableVersion;
        iht[1] = (uint)nParts;
        iht[2] = (uint)(phtStart / 4);
        iht[3] = nImages > 0 ? (uint)(ihStart / 4) : 0;
        iht[4] = 0;
        if (arch == BootArch.Zynq)
        {
            for (int i = 5; i < 16; i++)
            {
                iht[i] = 0xFFFFFFFF;
            }
        }
        else
        {
            iht[5] = image.BootDevice;
            iht[15] = Checksum(iht.AsSpan(0, 15));
        }

        WriteWords(buf, BootLayout.ImageHeaderTableOffset, iht);

        // Image headers.
        int firstPart = 0;
        for (int i = 0; i < nImages; i++)
        {
            long at = ihStart + (long)i * BootLayout.ImageHeaderSize;
            var words = new uint[4];
            words[0] = i + 1 < nImages ? (uint)((at + BootLayout.ImageHeaderSize) / 4) : 0;
            words[1] = (uint)((phtStart + (long)firstPart * BootLayout.PartitionHeaderSize) / 4);
            words[2] = 0;
            words[3] = (uint)images[i].Partitions.Count;
            WriteWords(buf, at, words);
            EncodeName(images[i].Name, warnings).CopyTo(buf, at + 16);
            firstPart += images[i].Partitions.Count;
        }

        // Partition headers.
        for (int j = 0; j < placed.Count; j++)
        {
            var pl = placed[j];
            var p = pl.Partition;
            long at = phtStart + (long)j * BootLayout.PartitionHeaderSize;
            uint ihWord = (uint)((ihStart + (long)pl.ImageIndex * BootLayout.ImageHeaderSize) / 4);
            uint dataWord = (uint)(pl.Position / 4);
            uint sectionCount = pl.FirstInImage ? (uint)pl.PartitionsInImage : 0;
            uint checksumOff = Relocate(p, p.ChecksumOffset, pl.Position, warnings, "checksum");
            uint acOff = Relocate(p, p.AuthCertOffset, pl.Position, warnings, "authentication certificate");
            var w = new uint[16];
            w[0] = pl.Lengths.EncryptedWords;
            w[1] = pl.Lengths.UnencryptedWords;
            w[2] = pl.Lengths.TotalWords;
            if (arch == BootArch.Zynq)
            {
                w[3] = (uint)p.LoadAddress;
                w[4] = (uint)p.ExecAddress;
                w[5] = dataWord;
                w[6] = pl.Attributes;
                w[7] = sectionCount;
                w[8] = checksumOff;
                w[9] = ihWord;
                w[10] = acOff;
            }
            else
            {
                w[3] = j + 1 < placed.Count ? (uint)((at + BootLayout.PartitionHeaderSize) / 4) : 0;
                w[4] = (uint)p.ExecAddress;
                w[5] = (uint)(p.ExecAddress >> 32);
                w[6] = (uint)p.LoadAddress;
                w[7] = (uint)(p.LoadAddress >> 32);
                w[8] = dataWord;
                w[9] = pl.Attributes;
                w[10] = sectionCount;
                w[11] = checksumOff;
                w[12] = ihWord;
                w[13] = acOff;
                w[14] = (uint)j;
            }

            w[15] = Checksum(w.AsSpan(0, 15));
            WriteWords(buf, at, w);
        }

        var nullWords = new uint[16];
        nullWords[15] = 0xFFFFFFFF;
        WriteWords(buf, nullHeader, nullWords);

        // Partition data.
        foreach (var pl in placed)
        {
            pl.Bytes.CopyTo(buf, pl.Position);
            layout.Add(new LayoutRegion(pl.Partition.ImageName, pl.Position, pl.Bytes.Length));
        }

        if (image.UsesSecurity)
        {
            warnings.Add("The image uses encryption or authentication; the rebuilt image may not boot.");
        }

        return new WriteResult(buf, layout, warnings);
    }

    /// <summary>Checks the model before writing.</summary>
    public static void Validate(BootImage image)
    {
        var boots = image.Partitions.Where(p => p.IsBootloader).ToList();
        if (boots.Count > 1)
        {
            throw new BootImageException("Only one partition can be the bootloader");
        }

        if (boots.Count == 1 && image.Partitions[0] != boots[0])
        {
            throw new BootImageException("The bootloader must be the first partition");
        }

        if (image.PmuFirmware is not null && boots.Count == 0)
        {
            throw new BootImageException("PMU firmware requires a bootloader partition");
        }

        if (image.Arch == BootArch.Zynq && image.PmuFirmware is not null)
        {
            throw new BootImageException("PMU firmware exists only on ZynqMP");
        }

        foreach (var p in image.Partitions)
        {
            if (p.Data.Length == 0)
            {
                throw new BootImageException($"Partition '{p.ImageName}' is empty");
            }

            if (image.Arch == BootArch.Zynq && (p.LoadAddress > uint.MaxValue || p.ExecAddress > uint.MaxValue))
            {
                throw new BootImageException($"Partition '{p.ImageName}': Zynq addresses are 32-bit");
            }
        }
    }

    private static Placed Prepare(BootImage image, BootPartition p)
    {
        var arch = image.Arch;
        if (p.Raw is StoredLengths raw)
        {
            var bytes = PadToWord(p.Data);
            if (raw.TotalWords * 4L != bytes.Length)
            {
                raw = raw with { TotalWords = (uint)(bytes.Length / 4) };
            }

            return new Placed { Partition = p, Bytes = bytes, Attributes = p.Attributes, Lengths = raw };
        }

        byte[] data = p.Data;
        uint attributes = p.Attributes;
        if (arch == BootArch.Zynq)
        {
            uint head = 0, tail = 0;
            if (PartitionAttributes.GetDestinationDevice(arch, attributes) != DestinationDevice.PL)
            {
                head = (uint)(p.LoadAddress % 4);
                uint rem = (uint)((p.LoadAddress + (ulong)data.Length) % 4);
                tail = rem == 0 ? 0 : 4 - rem;
            }

            attributes = (attributes & ~0xFu) | (head << 2) | tail;
            if (head != 0)
            {
                var withHead = new byte[head + data.Length];
                data.CopyTo(withHead, (int)head);
                data = withHead;
            }
        }

        if (p.IsBootloader && image.PmuFirmware is { } pmu)
        {
            var joined = new byte[BootLayout.Align(pmu.Length, 4) + data.Length];
            pmu.CopyTo(joined, 0);
            data.CopyTo(joined, BootLayout.Align(pmu.Length, 4));
            data = joined;
        }

        var padded = PadToWord(data);
        uint words = (uint)(padded.Length / 4);
        return new Placed { Partition = p, Bytes = padded, Attributes = attributes, Lengths = new StoredLengths(words, words, words) };
    }

    private static uint Relocate(BootPartition p, uint oldWordOffset, long newPosition, List<string> warnings, string what)
    {
        if (oldWordOffset == 0)
        {
            return 0;
        }

        long old = oldWordOffset * 4L;
        if (p.IsRaw && p.SourcePosition >= 0 && old >= p.SourcePosition && old < p.SourcePosition + p.Data.Length)
        {
            return (uint)((newPosition + (old - p.SourcePosition)) / 4);
        }

        warnings.Add($"Partition '{p.ImageName}': the {what} offset can't be kept and was cleared.");
        return 0;
    }

    private static byte[] PadToWord(byte[] data)
    {
        if (data.Length % 4 == 0)
        {
            return data;
        }

        var r = new byte[BootLayout.Align(data.Length, 4)];
        data.CopyTo(r, 0);
        return r;
    }

    /// <summary>~sum of 32-bit words.</summary>
    public static uint Checksum(ReadOnlySpan<uint> words)
    {
        uint sum = 0;
        foreach (uint w in words)
        {
            sum += w;
        }

        return ~sum;
    }

    /// <summary>
    /// Image name as stored in an image header: bytes in big-endian 32-bit words, one zero word as terminator
    /// (two when the length is a multiple of 4), then 0xFF up to 48 bytes.
    /// </summary>
    public static byte[] EncodeName(string name, List<string>? warnings = null)
    {
        byte[] raw = Encoding.UTF8.GetBytes(name);
        if (raw.Length > BootLayout.MaxImageNameLength)
        {
            warnings?.Add($"Image name '{name}' is longer than {BootLayout.MaxImageNameLength} bytes and was truncated.");
            raw = raw.AsSpan(0, BootLayout.MaxImageNameLength).ToArray();
        }

        var field = new byte[48];
        field.AsSpan().Fill(0xFF);
        int padded = (int)BootLayout.Align(raw.Length, 4);
        var tmp = new byte[padded];
        raw.CopyTo(tmp, 0);
        for (int i = 0; i < padded; i += 4)
        {
            field[i] = tmp[i + 3];
            field[i + 1] = tmp[i + 2];
            field[i + 2] = tmp[i + 1];
            field[i + 3] = tmp[i];
        }

        int terminators = raw.Length % 4 == 0 ? 2 : 1;
        field.AsSpan(padded, terminators * 4).Clear();
        return field;
    }

    private static void WriteWords(byte[] buf, long at, uint[] words)
    {
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan((int)at + i * 4), words[i]);
        }
    }
}
