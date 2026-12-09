namespace ZynqBootTool.Core.Boot;

/// <summary>One partition of a boot image: the data the FSBL (or BootROM) copies to its destination.</summary>
public sealed class BootPartition
{
    /// <summary>Name of the image the partition belongs to (usually the source file name).
    /// Consecutive partitions with the same name form one image with several partitions (an ELF with several segments).</summary>
    public string ImageName { get; set; } = "";

    /// <summary>Partition payload. For the bootloader on ZynqMP the PMU firmware is kept separately in <see cref="BootImage.PmuFirmware"/>.</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public ulong LoadAddress { get; set; }

    public ulong ExecAddress { get; set; }

    /// <summary>Raw attribute word. On Zynq the alignment bits 3:0 are recomputed on write unless the partition is raw.</summary>
    public uint Attributes { get; set; }

    /// <summary>This partition is the FSBL the BootROM loads (the boot header points to it).</summary>
    public bool IsBootloader { get; set; }

    /// <summary>Start a new image here even if the previous partition has the same image name.</summary>
    public bool StartsImage { get; set; } = true;

    /// <summary>Fixed byte offset of the partition in the image (BIF "offset="). Null: placed after the previous one.</summary>
    public long? Offset { get; set; }

    /// <summary>Lengths in words exactly as stored in the source image. Set only for encrypted or authenticated
    /// partitions, whose <see cref="Data"/> holds every stored word and is written back untouched.</summary>
    public StoredLengths? Raw { get; set; }

    /// <summary>Checksum offset read from the image (words). Kept for information: offsets change on rebuild.</summary>
    public uint ChecksumOffset { get; set; }

    /// <summary>Authentication certificate offset read from the image (words).</summary>
    public uint AuthCertOffset { get; set; }

    /// <summary>Byte offset of the data in the image this partition was read from (information only).</summary>
    public long SourcePosition { get; set; } = -1;

    /// <summary>File the data came from, if any (information only).</summary>
    public string? SourceFile { get; set; }

    public bool IsRaw => Raw is not null;

    /// <summary>The writer encrypts this partition (BIF encryption=aes); keys come from <see cref="AesKeys"/>
    /// (ZynqMP: one key file per partition) or from <see cref="BootImage.Security"/> (Zynq: one for the image).</summary>
    public bool Encrypt { get; set; }

    /// <summary>ZynqMP: the partition's AES key file (Key 0 and IV 0 shared by the image, Key 1 / IV 1 its own).</summary>
    public Secure.AesKeyFile? AesKeys { get; set; }

    public BootPartition Clone()
    {
        var p = (BootPartition)MemberwiseClone();
        p.Data = (byte[])Data.Clone();
        return p;
    }
}

/// <summary>Partition lengths in 32-bit words as the partition header stores them.</summary>
public sealed record StoredLengths(uint EncryptedWords, uint UnencryptedWords, uint TotalWords);

/// <summary>Boot header words 0x34..0x40 of a raw bootloader. On Zynq 0x38 is the load address and is not taken from here.</summary>
public sealed record RawBootLengths(uint Word34, uint Word38, uint Word3C, uint Word40);

/// <summary>Editable model of a whole BOOT.BIN.</summary>
public sealed class BootImage
{
    public BootImage(BootArch arch, BootHeader header)
    {
        Arch = arch;
        Header = header;
    }

    public BootArch Arch { get; }

    public BootHeader Header { get; set; }

    /// <summary>ZynqMP PMU firmware loaded by the BootROM together with the FSBL; null when absent.</summary>
    public byte[]? PmuFirmware { get; set; }

    /// <summary>ZynqMP: boot device for the rest of the partitions (image header table word 5; 0 = same as boot).</summary>
    public uint BootDevice { get; set; }

    /// <summary>Boot header length words (0x34, 0x38, 0x3C, 0x40) as stored, used when the bootloader is raw
    /// (encrypted or authenticated) and its lengths can't be recomputed.</summary>
    public RawBootLengths? RawBootLengths { get; set; }

    public List<BootPartition> Partitions { get; } = new();

    /// <summary>Remarks found while reading (unsupported or suspicious content).</summary>
    public List<string> Warnings { get; } = new();

    public BootPartition? Bootloader => Partitions.FirstOrDefault(p => p.IsBootloader);

    /// <summary>Keys and options for the checksums and signatures the writer creates (null: none given).</summary>
    public Secure.SecuritySettings? Security { get; set; }

    /// <summary>The image keeps encrypted or signed data as read (raw partitions, an encryption key source):
    /// a rebuild may make it unbootable.</summary>
    public bool UsesSecurity => (Header.KeySource != 0 && !GeneratesEncryption) || Partitions.Any(p => p.IsRaw);

    /// <summary>Some partitions ask the writer for a checksum or a signature (attribute bits).</summary>
    public bool RequestsSecurity => Partitions.Any(p => !p.IsRaw &&
        (p.Encrypt || PartitionAttributes.ChecksumType(p.Attributes) != 0 || PartitionAttributes.IsAuthenticated(p.Attributes)));

    /// <summary>Encryption is produced by the writer (some partition asks for it).</summary>
    public bool GeneratesEncryption => Partitions.Any(p => p.Encrypt && !p.IsRaw);

    public static BootImage CreateEmpty(BootArch arch) => new(arch, BootHeader.CreateDefault(arch));

    /// <summary>Groups consecutive partitions with the same image name, as they will be written.</summary>
    public IReadOnlyList<(string Name, IReadOnlyList<BootPartition> Partitions)> GetImages()
    {
        var result = new List<(string, IReadOnlyList<BootPartition>)>();
        List<BootPartition>? current = null;
        string? name = null;
        foreach (var p in Partitions)
        {
            if (current is null || p.StartsImage || p.ImageName != name || p.IsBootloader || current[0].IsBootloader)
            {
                current = new List<BootPartition>();
                name = p.ImageName;
                result.Add((name, current));
            }

            current.Add(p);
        }

        return result;
    }
}
