using System.Globalization;
using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Inputs;
using PA = ZynqBootTool.Core.Boot.PartitionAttributes;

namespace ZynqBootTool.Core.Boot;

/// <summary>Options for a file added to an image (the same as BIF attributes).</summary>
public sealed class AddOptions
{
    public bool Bootloader { get; set; }
    public ulong? Load { get; set; }
    public ulong? Startup { get; set; }
    public long? Offset { get; set; }
    public DestinationDevice? Device { get; set; }
    public DestinationCpu? Cpu { get; set; }
    public int? ExceptionLevel { get; set; }
    public bool TrustZone { get; set; }
    public PartitionOwner Owner { get; set; } = PartitionOwner.Fsbl;

    /// <summary>The same options as a BIF entry, so the add goes through exactly the BIF path.</summary>
    public BifEntry ToBifEntry(string fileName)
    {
        var e = new BifEntry { File = fileName };
        void Add(string n, string? v = null) => e.Attributes.Add(new BifOption(n, v, 0));
        if (Bootloader)
        {
            Add("bootloader");
        }

        if (Load is { } l)
        {
            Add("load", Hex((ulong)l));
        }

        if (Startup is { } s)
        {
            Add("startup", Hex((ulong)s));
        }

        if (Offset is { } o)
        {
            Add("offset", Hex((ulong)o));
        }

        if (Device is { } d)
        {
            Add("destination_device", d.ToString().ToLowerInvariant());
        }

        if (Cpu is { } c)
        {
            Add("destination_cpu", BifBuilder.CpuName(c));
        }

        if (ExceptionLevel is { } el)
        {
            Add("exception_level", "el-" + el.ToString(CultureInfo.InvariantCulture));
        }

        if (TrustZone)
        {
            Add("trustzone");
        }

        if (Owner == PartitionOwner.UBoot)
        {
            Add("partition_owner", "uboot");
        }

        return e;
    }

    private static string Hex(ulong v) => "0x" + v.ToString("X", CultureInfo.InvariantCulture);
}

/// <summary>Edit operations on whole images (groups of partitions with one image header).</summary>
public static class BootImageEditor
{
    /// <summary>Partitions of the image the given partition belongs to.</summary>
    public static IReadOnlyList<BootPartition> GroupOf(BootImage image, BootPartition p) =>
        image.GetImages().First(g => g.Partitions.Contains(p)).Partitions;

    /// <summary>Partitions made from a file, as a BIF entry with the given options would make them.</summary>
    public static List<BootPartition> PartitionsFromFile(BootImage image, byte[] content, string fileName, AddOptions options)
    {
        var entry = options.ToBifEntry(fileName);
        return BifBuilder.MakePartitions(entry, image.Arch, Path.GetFileName(fileName), content, out _);
    }

    /// <summary>Adds a file as a new image. A bootloader goes first, anything else at <paramref name="index"/> or the end.</summary>
    public static IReadOnlyList<BootPartition> AddFile(BootImage image, byte[] content, string fileName, AddOptions options, int? index = null)
    {
        if (options.Bootloader && image.Bootloader is not null)
        {
            throw new BootImageException("The image already has a bootloader");
        }

        var parts = PartitionsFromFile(image, content, fileName, options);
        int at = options.Bootloader ? 0 : Math.Clamp(index ?? image.Partitions.Count, image.Bootloader is null ? 0 : 1, image.Partitions.Count);
        image.Partitions.InsertRange(at, parts);
        return parts;
    }

    /// <summary>
    /// Replaces the data of the image containing <paramref name="target"/> with a file. Addresses come from the
    /// file when it is an ELF; attributes, name, bootloader flag and fixed offset are kept.
    /// </summary>
    public static IReadOnlyList<BootPartition> ReplaceImage(BootImage image, BootPartition target, byte[] content, string fileName, bool keepName = true)
    {
        var group = GroupOf(image, target);
        var first = group[0];
        var arch = image.Arch;
        var options = new AddOptions
        {
            Bootloader = first.IsBootloader,
            Offset = first.Offset,
            Device = PA.GetDestinationDevice(arch, first.Attributes),
            Owner = (PartitionOwner)PA.Get(first.Attributes, PA.OwnerShift, 3),
        };

        bool elf = ElfFile.IsElf(content);
        if (!elf)
        {
            options.Load = first.LoadAddress;
            options.Startup = first.ExecAddress;
        }

        var parts = PartitionsFromFile(image, content, fileName, options);
        foreach (var p in parts)
        {
            // Keep every attribute except what the new file decides (alignment on Zynq, AArch32/64 for ELF on ZynqMP).
            uint keep = first.Attributes;
            if (arch == BootArch.ZynqMP && elf)
            {
                keep = PA.Set(keep, PA.ExecState32Shift, 1, PA.Get(p.Attributes, PA.ExecState32Shift, 1));
            }

            p.Attributes = keep;
            if (keepName)
            {
                p.ImageName = first.ImageName;
            }
        }

        int at = image.Partitions.IndexOf(first);
        foreach (var p in group)
        {
            image.Partitions.Remove(p);
        }

        image.Partitions.InsertRange(at, parts);
        return parts;
    }

    public static void RemoveImage(BootImage image, BootPartition target)
    {
        foreach (var p in GroupOf(image, target).ToList())
        {
            image.Partitions.Remove(p);
        }
    }

    /// <summary>Moves the image one place up (-1) or down (+1). Returns false when it can't move.</summary>
    public static bool MoveImage(BootImage image, BootPartition target, int direction)
    {
        var groups = image.GetImages().Select(g => g.Partitions.ToList()).ToList();
        int i = groups.FindIndex(g => g.Contains(target));
        int j = i + Math.Sign(direction);
        if (i < 0 || j < 0 || j >= groups.Count || groups[i][0].IsBootloader || groups[j][0].IsBootloader)
        {
            return false;
        }

        (groups[i], groups[j]) = (groups[j], groups[i]);
        image.Partitions.Clear();
        foreach (var g in groups)
        {
            g[0].StartsImage = true;
            image.Partitions.AddRange(g);
        }

        return true;
    }

    /// <summary>Sets or clears the bootloader flag; the bootloader is moved to the front.</summary>
    public static void SetBootloader(BootImage image, BootPartition target, bool value)
    {
        var group = GroupOf(image, target);
        if (value)
        {
            if (group.Count > 1)
            {
                throw new BootImageException("A bootloader must be a single partition");
            }

            foreach (var p in image.Partitions)
            {
                p.IsBootloader = false;
            }

            target.IsBootloader = true;
            image.Partitions.Remove(target);
            image.Partitions.Insert(0, target);
        }
        else
        {
            target.IsBootloader = false;
        }
    }

    /// <summary>Loads PMU firmware from an ELF or a raw binary (ZynqMP).</summary>
    public static void SetPmuFirmware(BootImage image, byte[]? content)
    {
        if (image.Arch != BootArch.ZynqMP && content is not null)
        {
            throw new BootImageException("PMU firmware exists only on ZynqMP");
        }

        image.PmuFirmware = content is null ? null : ElfFile.IsElf(content) ? ElfFile.Parse(content).Combine().Data : content;
    }
}
