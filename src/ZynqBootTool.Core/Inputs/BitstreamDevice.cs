using System.Buffers.Binary;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Inputs;

/// <summary>FPGA device a bitstream was made for, from the IDCODE the bitstream writes.</summary>
public sealed record BitstreamDevice(uint IdCode, BootArch? Family, string Name)
{
    private const uint SyncWord = 0xAA995566;
    private const uint WriteIdCode = 0x30018001; // type 1 packet: write 1 word to register 0x0C (IDCODE)

    // Zynq-7000: IDCODE 0x0372x093 / 0x0373x093, device code in bits 16:12 (U-Boot include/zynqpl.h).
    private static readonly Dictionary<uint, string> Zynq = new()
    {
        [0x03] = "XC7Z007S", [0x02] = "XC7Z010", [0x04] = "XC7Z010 (LR)", [0x1C] = "XC7Z012S",
        [0x08] = "XC7Z014S", [0x1B] = "XC7Z015", [0x09] = "XA7Z020 (LR)", [0x07] = "XC7Z020",
        [0x0C] = "XC7Z030", [0x12] = "XC7Z035", [0x11] = "XC7Z045", [0x16] = "XC7Z100",
    };

    // Zynq UltraScale+: IDCODE 0x047xx093, device in bits 19:12 (U-Boot board/xilinx/zynqmp/zynqmp.c, v2020.01).
    private static readonly Dictionary<uint, string> ZynqMP = new()
    {
        [0x10] = "XCZU3", [0x11] = "XCZU2", [0x20] = "XCZU5", [0x21] = "XCZU4", [0x30] = "XCZU7",
        [0x38] = "XCZU9", [0x39] = "XCZU6", [0x40] = "XCZU11", [0x50] = "XCZU15", [0x58] = "XCZU19",
        [0x59] = "XCZU17", [0x60] = "XCZU28", [0x61] = "XCZU21", [0x62] = "XCZU29", [0x63] = "XCZU23",
        [0x64] = "XCZU27", [0x65] = "XCZU25", [0x66] = "XCZU39", [0x7B] = "XCZU48", [0x7E] = "XCZU49",
    };

    /// <summary>Device for an IDCODE; the revision (bits 31:28) is ignored.</summary>
    public static BitstreamDevice FromIdCode(uint idcode)
    {
        uint id = idcode & 0x0FFFFFFF;
        if ((id & 0x0FFE0FFF) == 0x03720093)
        {
            uint code = (id >> 12) & 0x1F;
            return new BitstreamDevice(idcode, BootArch.Zynq, Zynq.TryGetValue(code, out var n) ? n : "Zynq-7000");
        }

        if ((id & 0x0FF00FFF) == 0x04700093)
        {
            uint code = (id >> 12) & 0xFF;
            return new BitstreamDevice(idcode, BootArch.ZynqMP, ZynqMP.TryGetValue(code, out var n) ? n : "Zynq UltraScale+");
        }

        return new BitstreamDevice(idcode, null, "unknown device");
    }

    /// <summary>Looks for the IDCODE write after the sync word in partition data (little-endian words, as in a boot image).</summary>
    public static BitstreamDevice? FromPartitionData(ReadOnlySpan<byte> data)
    {
        bool synced = false;
        int limit = Math.Min(data.Length - 8, 4096);
        for (int i = 0; i <= limit; i += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            if (w == SyncWord)
            {
                synced = true;
            }
            else if (synced && w == WriteIdCode)
            {
                return FromIdCode(BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 4)..]));
            }
        }

        return null;
    }

    public override string ToString() => $"{Name} (IDCODE 0x{IdCode:X8})";
}
