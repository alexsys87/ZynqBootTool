using System.Buffers.Binary;
using ZynqBootTool.Core.Inputs;

namespace ZynqBootTool.Core.Boot;

/// <summary>What a partition holds, guessed from attributes and content.</summary>
public enum PartitionKind
{
    Bootloader,
    Bitstream,
    Executable,
    UImage,
    DeviceTree,
    Fit,
    Gzip,
    Data,
    Encrypted,
}

/// <summary>Formats a partition can be saved in.</summary>
public enum ExportFormat
{
    /// <summary>Payload as stored in the image.</summary>
    Raw,

    /// <summary>ELF with one segment per partition of the image (load and entry addresses kept).</summary>
    Elf,

    /// <summary>.bit file: header plus big-endian payload.</summary>
    Bit,

    /// <summary>Big-endian bitstream payload, as Vivado writes a .bin.</summary>
    BitstreamBin,
}

public static class PartitionContent
{
    public static PartitionKind Detect(BootArch arch, BootPartition p)
    {
        if (p.IsRaw)
        {
            return PartitionKind.Encrypted;
        }

        if (p.IsBootloader)
        {
            return PartitionKind.Bootloader;
        }

        if (PartitionAttributes.GetDestinationDevice(arch, p.Attributes) == DestinationDevice.PL)
        {
            return PartitionKind.Bitstream;
        }

        var d = p.Data;
        if (d.Length >= 64 && BinaryPrimitives.ReadUInt32BigEndian(d) == 0x27051956)
        {
            return PartitionKind.UImage;
        }

        if (d.Length >= 40 && BinaryPrimitives.ReadUInt32BigEndian(d) == 0xD00DFEED)
        {
            return Payload.DeviceTrees.IsFit(d) ? PartitionKind.Fit : PartitionKind.DeviceTree;
        }

        if (d.Length >= 2 && d[0] == 0x1F && d[1] == 0x8B)
        {
            return PartitionKind.Gzip;
        }

        return p.ExecAddress != 0 ? PartitionKind.Executable : PartitionKind.Data;
    }

    /// <summary>uImage type name from its header (kernel, ramdisk, script...), or null.</summary>
    public static string? UImageType(byte[] data)
    {
        if (data.Length < 64 || BinaryPrimitives.ReadUInt32BigEndian(data) != 0x27051956)
        {
            return null;
        }

        return data[30] switch
        {
            1 => "standalone",
            2 => "kernel",
            3 => "ramdisk",
            4 => "multi",
            5 => "firmware",
            6 => "script",
            7 => "filesystem",
            8 => "flat_dt",
            _ => $"type {data[30]}",
        };
    }

    public static IReadOnlyList<ExportFormat> FormatsFor(BootArch arch, BootPartition p)
    {
        var kind = Detect(arch, p);
        return kind switch
        {
            PartitionKind.Bitstream => new[] { ExportFormat.Bit, ExportFormat.BitstreamBin, ExportFormat.Raw },
            PartitionKind.Bootloader or PartitionKind.Executable => new[] { ExportFormat.Elf, ExportFormat.Raw },
            _ => new[] { ExportFormat.Raw, ExportFormat.Elf },
        };
    }

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Elf => ".elf",
        ExportFormat.Bit => ".bit",
        _ => ".bin",
    };

    /// <summary>File name suggestion for a partition in a given format.</summary>
    public static string SuggestFileName(BootPartition p, ExportFormat format)
    {
        string name = Sanitize(p.ImageName);
        string ext = Path.GetExtension(name);
        bool keep = format switch
        {
            ExportFormat.Elf => ext.Equals(".elf", StringComparison.OrdinalIgnoreCase),
            ExportFormat.Bit => ext.Equals(".bit", StringComparison.OrdinalIgnoreCase),
            ExportFormat.BitstreamBin => false,
            _ => ext.Length > 0 && !ext.Equals(".elf", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".bit", StringComparison.OrdinalIgnoreCase),
        };
        return keep ? name : Path.GetFileNameWithoutExtension(name) + Extension(format);
    }

    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(ExtraInvalidChars).ToHashSet();
        var chars = name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray();
        string s = new string(chars).Trim().TrimEnd('.');
        return s.Length == 0 ? "partition" : s;
    }

    /// <summary>True when an ELF for the partition should be 64-bit (ZynqMP, AArch64 execution state, A53).</summary>
    public static bool Is64Bit(BootArch arch, BootPartition p)
    {
        if (arch == BootArch.Zynq || PartitionAttributes.Get(p.Attributes, PartitionAttributes.ExecState32Shift, 1) != 0)
        {
            return false;
        }

        var cpu = (DestinationCpu)PartitionAttributes.Get(p.Attributes, PartitionAttributes.DestCpuShift, 0xF);
        return cpu is DestinationCpu.None or DestinationCpu.A53Core0 or DestinationCpu.A53Core1 or DestinationCpu.A53Core2 or DestinationCpu.A53Core3;
    }

    /// <summary>Bytes of a partition (or of the whole image it belongs to, for ELF) in the given format.</summary>
    public static byte[] Export(BootImage image, BootPartition p, ExportFormat format)
    {
        switch (format)
        {
            case ExportFormat.Raw:
                return (byte[])p.Data.Clone();
            case ExportFormat.BitstreamBin:
                return BitstreamFile.FromPartitionData(p.Data);
            case ExportFormat.Bit:
                return BitstreamFile.BuildBit(
                    BitstreamFile.FromPartitionData(p.Data),
                    Path.GetFileNameWithoutExtension(p.ImageName),
                    image.Arch == BootArch.Zynq ? "xc7z" : "xczu",
                    DateTime.Now);
            case ExportFormat.Elf:
                var group = image.GetImages().First(g => g.Partitions.Contains(p)).Partitions;
                if (!p.IsBootloader && group.Count > 1)
                {
                    return ElfFor(image.Arch, group);
                }

                return ElfFor(image.Arch, new[] { p });
            default:
                throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    /// <summary>ELF made of the given partitions; the first one gives the entry point.</summary>
    public static byte[] ElfFor(BootArch arch, IReadOnlyList<BootPartition> parts)
    {
        bool is64 = Is64Bit(arch, parts[0]);
        var blocks = parts.Select(x => (x.LoadAddress, x.Data)).ToList();
        return ElfFile.Build(is64, is64 ? ElfFile.MachineAArch64 : ElfFile.MachineArm, parts[0].ExecAddress, blocks);
    }

    /// <summary>PMU firmware as an ELF loaded at the PMU RAM base 0xFFDC0000.</summary>
    public static byte[] PmuElf(byte[] pmu) =>
        ElfFile.Build(false, ElfFile.MachineMicroBlaze, PmuRamBase, new[] { (PmuRamBase, pmu) });

    public const ulong PmuRamBase = 0xFFDC0000;

    private static readonly char[] ExtraInvalidChars = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
}
