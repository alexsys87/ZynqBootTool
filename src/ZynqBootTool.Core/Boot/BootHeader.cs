using System.Buffers.Binary;

namespace ZynqBootTool.Core.Boot;

/// <summary>
/// The 0x8C0-byte boot header read by the BootROM. Fields that depend on the layout (source offset, lengths, table
/// offsets, checksum) are recomputed by <see cref="BootImageWriter"/>; everything else is kept as is, so editing an
/// image made by bootgen does not lose register init values, key source, user words and so on.
/// </summary>
public sealed class BootHeader
{
    public const int OffKeySource = 0x28;
    public const int OffWord2C = 0x2C;
    public const int OffSourceOffset = 0x30;
    public const int OffLength34 = 0x34;
    public const int OffWord38 = 0x38;
    public const int OffWord3C = 0x3C;
    public const int OffTotalLength40 = 0x40;
    public const int OffAttributes44 = 0x44;
    public const int OffChecksum = 0x48;
    public const int OffImageHeaderTable = 0x98;
    public const int OffPartitionHeaderTable = 0x9C;

    private readonly byte[] _raw;

    public BootHeader(byte[] raw)
    {
        if (raw.Length != BootLayout.HeaderSize)
        {
            throw new ArgumentException($"Boot header must be 0x{BootLayout.HeaderSize:X} bytes", nameof(raw));
        }

        _raw = raw;
    }

    /// <summary>Copy of the header bytes.</summary>
    public byte[] ToArray() => (byte[])_raw.Clone();

    public BootHeader Clone() => new(ToArray());

    public uint this[int offset]
    {
        get => BinaryPrimitives.ReadUInt32LittleEndian(_raw.AsSpan(offset));
        set => BinaryPrimitives.WriteUInt32LittleEndian(_raw.AsSpan(offset), value);
    }

    /// <summary>Key source / encryption status (0 = not encrypted).</summary>
    public uint KeySource { get => this[OffKeySource]; set => this[OffKeySource] = value; }

    /// <summary>Zynq: header version (0x01010000). ZynqMP: FSBL execution address.</summary>
    public uint Word2C { get => this[OffWord2C]; set => this[OffWord2C] = value; }

    /// <summary>Zynq: QSPI configuration word. ZynqMP: FSBL image attributes (target CPU in bits 11:10).</summary>
    public uint Attributes { get => this[OffAttributes44]; set => this[OffAttributes44] = value; }

    public uint Checksum => this[OffChecksum];

    public uint SourceOffset => this[OffSourceOffset];

    /// <summary>~sum of the words from the width detection word (0x20) to 0x44.</summary>
    public uint ComputeChecksum()
    {
        uint sum = 0;
        for (int o = 0x20; o < OffChecksum; o += 4)
        {
            sum += this[o];
        }

        return ~sum;
    }

    public void UpdateChecksum() => this[OffChecksum] = ComputeChecksum();

    public bool IsValidSignature => this[0x20] == BootLayout.WidthDetect && this[0x24] == BootLayout.ImageId;

    /// <summary>Register initialization pairs that are in use (address != 0xFFFFFFFF).</summary>
    public IReadOnlyList<RegisterInit> GetRegisterInit(BootArch arch)
    {
        var list = new List<RegisterInit>();
        int start = BootLayout.RegisterInitOffset(arch);
        for (int i = 0; i < BootLayout.RegisterInitCount; i++)
        {
            uint address = this[start + i * 8];
            if (address == 0xFFFFFFFF)
            {
                break;
            }

            list.Add(new RegisterInit(address, this[start + i * 8 + 4]));
        }

        return list;
    }

    public void SetRegisterInit(BootArch arch, IReadOnlyList<RegisterInit> values)
    {
        if (values.Count > BootLayout.RegisterInitCount)
        {
            throw new BootImageException($"At most {BootLayout.RegisterInitCount} register init pairs are allowed");
        }

        int start = BootLayout.RegisterInitOffset(arch);
        for (int i = 0; i < BootLayout.RegisterInitCount; i++)
        {
            bool used = i < values.Count;
            this[start + i * 8] = used ? values[i].Address : 0xFFFFFFFF;
            this[start + i * 8 + 4] = used ? values[i].Value : 0;
        }
    }

    /// <summary>Header as bootgen writes it for a new image.</summary>
    public static BootHeader CreateDefault(BootArch arch, uint zynqMPFsblAttributes = 0x800)
    {
        var h = new BootHeader(new byte[BootLayout.HeaderSize]);
        bool a64 = arch == BootArch.ZynqMP && ((zynqMPFsblAttributes >> 10) & 3) == 2;
        for (int i = 0; i < 8; i++)
        {
            h[i * 4] = a64 ? BootLayout.A64JumpToSelf : BootLayout.ArmJumpToSelf;
        }

        h[0x20] = BootLayout.WidthDetect;
        h[0x24] = BootLayout.ImageId;
        if (arch == BootArch.Zynq)
        {
            h[OffWord2C] = BootLayout.ZynqHeaderVersion;
            h[OffAttributes44] = 1;
        }
        else
        {
            h[OffAttributes44] = zynqMPFsblAttributes;
            h[0x6C] = BootLayout.ZynqMPPufShutter;
        }

        h.SetRegisterInit(arch, Array.Empty<RegisterInit>());
        int regEnd = BootLayout.RegisterInitOffset(arch) + BootLayout.RegisterInitCount * 8;
        for (int o = regEnd; o < BootLayout.HeaderSize; o += 4)
        {
            h[o] = 0xFFFFFFFF;
        }

        return h;
    }
}

/// <summary>One register write performed by the BootROM before loading the FSBL.</summary>
public readonly record struct RegisterInit(uint Address, uint Value);
