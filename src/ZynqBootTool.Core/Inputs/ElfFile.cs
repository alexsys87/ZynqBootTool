using System.Buffers.Binary;
using System.Text;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Inputs;

/// <summary>Loadable segment of an ELF file.</summary>
public sealed record ElfSegment(ulong PhysicalAddress, ulong VirtualAddress, byte[] Data, ulong MemorySize, uint Flags);

/// <summary>Minimal little-endian ELF32/ELF64 reader and writer: enough to take PT_LOAD segments the way bootgen does.</summary>
public sealed class ElfFile
{
    public const ushort MachineArm = 40;
    public const ushort MachineAArch64 = 183;
    public const ushort MachineMicroBlaze = 189;

    private const uint PtLoad = 1;

    public ElfFile(bool is64, ushort machine, ulong entry, IReadOnlyList<ElfSegment> segments)
    {
        Is64 = is64;
        Machine = machine;
        Entry = entry;
        Segments = segments;
    }

    public bool Is64 { get; }

    public ushort Machine { get; }

    public ulong Entry { get; }

    /// <summary>PT_LOAD segments with a non-zero file size, in program header order.</summary>
    public IReadOnlyList<ElfSegment> Segments { get; }

    public static bool IsElf(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F';

    public static ElfFile Parse(byte[] data)
    {
        if (!IsElf(data) || data.Length < 0x34)
        {
            throw new BootImageException("Not an ELF file");
        }

        bool is64 = data[4] switch
        {
            1 => false,
            2 => true,
            _ => throw new BootImageException("Unknown ELF class"),
        };
        if (data[5] != 1)
        {
            throw new BootImageException("Big-endian ELF files are not supported");
        }

        var s = data.AsSpan();
        ushort machine = U16(s, 0x12);
        ulong entry;
        ulong phoff;
        int phentsize;
        int phnum;
        if (is64)
        {
            if (data.Length < 0x40)
            {
                throw new BootImageException("Truncated ELF header");
            }

            entry = U64(s, 0x18);
            phoff = U64(s, 0x20);
            phentsize = U16(s, 0x36);
            phnum = U16(s, 0x38);
        }
        else
        {
            entry = U32(s, 0x18);
            phoff = U32(s, 0x1C);
            phentsize = U16(s, 0x2A);
            phnum = U16(s, 0x2C);
        }

        // Program headers (all types) first: bootgen's address fix-ups look at every one of them.
        var headers = new List<(uint Type, ulong Offset, ulong VAddr, ulong PAddr, ulong FileSize, ulong MemSize, uint Flags)>();
        for (int i = 0; i < phnum; i++)
        {
            ulong o = phoff + (ulong)(i * phentsize);
            if (o + (ulong)phentsize > (ulong)data.Length || phentsize < (is64 ? 0x38 : 0x20))
            {
                throw new BootImageException("Truncated ELF program header table");
            }

            int p = (int)o;
            if (is64)
            {
                headers.Add((U32(s, p), U64(s, p + 8), U64(s, p + 0x10), U64(s, p + 0x18), U64(s, p + 0x20), U64(s, p + 0x28), U32(s, p + 4)));
            }
            else
            {
                headers.Add((U32(s, p), U32(s, p + 4), U32(s, p + 8), U32(s, p + 0xC), U32(s, p + 0x10), U32(s, p + 0x14), U32(s, p + 0x18)));
            }
        }

        // Some linkers leave the physical addresses all equal (often zero): then the virtual ones are meant.
        if (headers.Count > 0 && headers.All(h => h.PAddr == headers[0].PAddr))
        {
            for (int i = 0; i < headers.Count; i++)
            {
                headers[i] = headers[i] with { PAddr = headers[i].VAddr };
            }
        }

        var sections = ReadSections(data, is64);
        var segments = new List<ElfSegment>();
        for (int i = 0; i < headers.Count; i++)
        {
            var h = headers[i];
            if (h.Offset + h.FileSize > (ulong)data.Length)
            {
                throw new BootImageException($"ELF segment {i} lies outside the file");
            }

            // GNU ld may map the ELF header itself into the first segment: skip up to the first real section.
            if (h.FileSize >= 4 && IsElf(data.AsSpan((int)h.Offset)))
            {
                var first = sections
                    .Where(x => x.Type == 1 && (x.Flags & 2) != 0 && x.Addr >= h.VAddr && x.Addr + x.Size <= h.PAddr + h.FileSize)
                    .OrderBy(x => x.Addr)
                    .Cast<(uint Type, ulong Flags, ulong Addr, ulong Size)?>()
                    .FirstOrDefault();
                if (first is null)
                {
                    h = h with { FileSize = 0, MemSize = 0 };
                }
                else
                {
                    ulong skip = first.Value.Addr - h.VAddr;
                    h = h with { Offset = h.Offset + skip, PAddr = h.PAddr + skip, VAddr = h.VAddr + skip, FileSize = h.FileSize - skip, MemSize = h.MemSize - skip };
                }
            }

            if (h.Type != PtLoad || h.FileSize == 0)
            {
                continue;
            }

            segments.Add(new ElfSegment(h.PAddr, h.VAddr, data.AsSpan((int)h.Offset, (int)h.FileSize).ToArray(), h.MemSize, h.Flags));
        }

        if (segments.Count == 0)
        {
            throw new BootImageException("ELF file has no loadable data");
        }

        return new ElfFile(is64, machine, entry, segments);
    }

    private static List<(uint Type, ulong Flags, ulong Addr, ulong Size)> ReadSections(byte[] data, bool is64)
    {
        var s = data.AsSpan();
        var list = new List<(uint, ulong, ulong, ulong)>();
        ulong shoff = is64 ? U64(s, 0x28) : U32(s, 0x20);
        int shentsize = U16(s, is64 ? 0x3A : 0x2E);
        int shnum = U16(s, is64 ? 0x3C : 0x30);
        if (shoff == 0 || shentsize < (is64 ? 0x40 : 0x28))
        {
            return list;
        }

        for (int i = 0; i < shnum; i++)
        {
            ulong o = shoff + (ulong)(i * shentsize);
            if (o + (ulong)shentsize > (ulong)data.Length)
            {
                break;
            }

            int p = (int)o;
            list.Add(is64
                ? (U32(s, p + 4), U64(s, p + 8), U64(s, p + 0x10), U64(s, p + 0x20))
                : (U32(s, p + 4), U32(s, p + 8), U32(s, p + 0xC), U32(s, p + 0x14)));
        }

        return list;
    }

    /// <summary>All segments joined into one block, gaps filled with zeros (how bootgen loads a bootloader or PMU firmware).</summary>
    public (ulong LoadAddress, byte[] Data) Combine()
    {
        ulong start = Segments[0].PhysicalAddress;
        ulong prevEnd = start;
        var ms = new MemoryStream();
        foreach (var seg in Segments)
        {
            if (seg.PhysicalAddress < prevEnd)
            {
                throw new BootImageException("ELF segments overlap or are not in address order");
            }

            ulong gap = seg.PhysicalAddress - prevEnd;
            if (gap > 256UL * 1024 * 1024)
            {
                throw new BootImageException("ELF segments are too far apart to be combined");
            }

            ms.Write(new byte[gap]);
            ms.Write(seg.Data);
            prevEnd = seg.PhysicalAddress + (ulong)seg.Data.Length;
        }

        return (start, ms.ToArray());
    }

    /// <summary>Writes an executable ELF with one PT_LOAD segment per block (used to unpack partitions).</summary>
    public static byte[] Build(bool is64, ushort machine, ulong entry, IReadOnlyList<(ulong Address, byte[] Data)> blocks)
    {
        int ehsize = is64 ? 0x40 : 0x34;
        int phentsize = is64 ? 0x38 : 0x20;
        int dataStart = (int)BootLayout.Align(ehsize + phentsize * blocks.Count, 16);
        var offsets = new List<int>();
        int pos = dataStart;
        foreach (var b in blocks)
        {
            offsets.Add(pos);
            pos = (int)BootLayout.Align(pos + b.Data.Length, 16);
        }

        // Minimal section header table: null section and .shstrtab, so tools like readelf are happy.
        byte[] shstr = Encoding.ASCII.GetBytes("\0.shstrtab\0");
        int shstrOff = pos;
        int shoff = (int)BootLayout.Align(shstrOff + shstr.Length, 8);
        int shentsize = is64 ? 0x40 : 0x28;
        var buf = new byte[shoff + shentsize * 2];
        var s = buf.AsSpan();
        buf[0] = 0x7F; buf[1] = (byte)'E'; buf[2] = (byte)'L'; buf[3] = (byte)'F';
        buf[4] = (byte)(is64 ? 2 : 1);
        buf[5] = 1; // little endian
        buf[6] = 1; // version
        W16(s, 0x10, 2); // ET_EXEC
        W16(s, 0x12, machine);
        W32(s, 0x14, 1);
        if (is64)
        {
            W64(s, 0x18, entry);
            W64(s, 0x20, (ulong)ehsize);
            W64(s, 0x28, (ulong)shoff);
            W16(s, 0x34, (ushort)ehsize);
            W16(s, 0x36, (ushort)phentsize);
            W16(s, 0x38, (ushort)blocks.Count);
            W16(s, 0x3A, (ushort)shentsize);
            W16(s, 0x3C, 2);
            W16(s, 0x3E, 1);
        }
        else
        {
            W32(s, 0x18, (uint)entry);
            W32(s, 0x1C, (uint)ehsize);
            W32(s, 0x20, (uint)shoff);
            W32(s, 0x24, machine == MachineArm ? 0x05000000u : 0u); // EABI5
            W16(s, 0x28, (ushort)ehsize);
            W16(s, 0x2A, (ushort)phentsize);
            W16(s, 0x2C, (ushort)blocks.Count);
            W16(s, 0x2E, (ushort)shentsize);
            W16(s, 0x30, 2);
            W16(s, 0x32, 1);
        }

        for (int i = 0; i < blocks.Count; i++)
        {
            int p = ehsize + i * phentsize;
            var (addr, data) = blocks[i];
            const uint flagsRwx = 7;
            W32(s, p, PtLoad);
            if (is64)
            {
                W32(s, p + 4, flagsRwx);
                W64(s, p + 8, (ulong)offsets[i]);
                W64(s, p + 0x10, addr);
                W64(s, p + 0x18, addr);
                W64(s, p + 0x20, (ulong)data.Length);
                W64(s, p + 0x28, (ulong)data.Length);
                W64(s, p + 0x30, 4);
            }
            else
            {
                W32(s, p + 4, (uint)offsets[i]);
                W32(s, p + 8, (uint)addr);
                W32(s, p + 0xC, (uint)addr);
                W32(s, p + 0x10, (uint)data.Length);
                W32(s, p + 0x14, (uint)data.Length);
                W32(s, p + 0x18, flagsRwx);
                W32(s, p + 0x1C, 4);
            }

            data.CopyTo(buf, offsets[i]);
        }

        shstr.CopyTo(buf, shstrOff);
        int sh = shoff + shentsize; // section 1: .shstrtab
        W32(s, sh, 1);
        W32(s, sh + 4, 3); // SHT_STRTAB
        if (is64)
        {
            W64(s, sh + 0x18, (ulong)shstrOff);
            W64(s, sh + 0x20, (ulong)shstr.Length);
            W64(s, sh + 0x30, 1);
        }
        else
        {
            W32(s, sh + 0x10, (uint)shstrOff);
            W32(s, sh + 0x14, (uint)shstr.Length);
            W32(s, sh + 0x20, 1);
        }

        return buf;
    }

    private static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
    private static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
    private static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s[o..]);
    private static void W16(Span<byte> s, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(s[o..], v);
    private static void W32(Span<byte> s, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(s[o..], v);
    private static void W64(Span<byte> s, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(s[o..], v);
}
