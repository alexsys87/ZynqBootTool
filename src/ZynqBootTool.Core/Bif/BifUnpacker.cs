using System.Globalization;
using ZynqBootTool.Core.Boot;
using PA = ZynqBootTool.Core.Boot.PartitionAttributes;

namespace ZynqBootTool.Core.Bif;

/// <summary>Result of unpacking: the BIF and the files it refers to.</summary>
public sealed record UnpackResult(BifDocument Bif, IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> Warnings);

/// <summary>
/// Turns a boot image into files and a BIF that rebuilds it: executables and multi-partition images become ELF
/// files, bitstreams .bit files, the rest raw binaries with load/startup attributes.
/// </summary>
public static class BifUnpacker
{
    public static UnpackResult Unpack(BootImage image)
    {
        var arch = image.Arch;
        var bif = new BifDocument { Name = "the_ROM_image" };
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        string Unique(string name)
        {
            string candidate = name;
            int n = 1;
            while (files.ContainsKey(candidate) || candidate.Equals("boot.bif", StringComparison.OrdinalIgnoreCase)
                   || candidate.Equals("regs.int", StringComparison.OrdinalIgnoreCase))
            {
                // Same base name in a subfolder: bootgen names images after the file name only, so the name survives.
                candidate = $"{n++}/{name}";
            }

            return candidate;
        }

        var regs = image.Header.GetRegisterInit(arch);
        if (regs.Count > 0)
        {
            files["regs.int"] = System.Text.Encoding.ASCII.GetBytes(RegisterInitFile.Format(regs));
            var init = new BifEntry { File = "regs.int" };
            init.Attributes.Add(new BifOption("init", null, 0));
            bif.Entries.Add(init);
        }

        if (arch == BootArch.ZynqMP && image.BootDevice != 0)
        {
            string? dev = image.BootDevice switch
            {
                1 => "qspi32", 2 => "qspi24", 3 => "nand", 4 => "sd0", 5 => "sd1", 6 => "sd-ls",
                7 => "mmc", 8 => "usb0", 9 => "ethernet", 10 => "pcie", 11 => "sata", _ => null,
            };
            if (dev is null)
            {
                warnings.Add($"Boot device {image.BootDevice} has no BIF name and was dropped.");
            }
            else
            {
                var e = new BifEntry { File = dev };
                e.Attributes.Add(new BifOption("boot_device", null, 0));
                bif.Entries.Add(e);
            }
        }

        var boot = image.Bootloader;
        if (arch == BootArch.ZynqMP && boot is not null)
        {
            uint core = (image.Header.Attributes >> 10) & 3;
            var cpu = (DestinationCpu)PA.Get(boot.Attributes, PA.DestCpuShift, 0xF);
            bool is64 = PartitionContent.Is64Bit(arch, boot);
            uint derived = cpu switch
            {
                DestinationCpu.A53Core0 => is64 ? 2u : 1u,
                DestinationCpu.R5Core0 => 0u,
                DestinationCpu.R5Lockstep => 3u,
                _ => 2u,
            };
            if (core != derived)
            {
                warnings.Add($"The boot header selects FSBL core {core}, which the bootloader's destination CPU doesn't imply; a rebuild will use core {derived}.");
            }
        }

        if (image.PmuFirmware is { } pmu)
        {
            string name = Unique("pmufw.elf");
            files[name] = PartitionContent.PmuElf(pmu);
            var e = new BifEntry { File = name };
            e.Attributes.Add(new BifOption("pmufw_image", null, 0));
            bif.Entries.Add(e);
        }

        foreach (var (imageName, parts) in image.GetImages())
        {
            var first = parts[0];
            var attrs = new List<BifOption>();
            string fileName;
            byte[] content;

            if (parts.Any(p => p.IsRaw))
            {
                warnings.Add($"'{imageName}' is encrypted or authenticated; it is saved as raw data and won't rebuild as it was.");
            }

            bool pl = PA.GetDestinationDevice(arch, first.Attributes) == DestinationDevice.PL;
            bool execState32 = arch == BootArch.ZynqMP && PA.Get(first.Attributes, PA.ExecState32Shift, 1) != 0;
            bool namedElf = imageName.EndsWith(".elf", StringComparison.OrdinalIgnoreCase);
            bool asElf = !pl && !first.IsRaw &&
                         (first.IsBootloader || parts.Count > 1 || execState32 || (first.ExecAddress != 0 && namedElf));

            if (pl && !first.IsRaw)
            {
                fileName = Unique(PartitionContent.SuggestFileName(first, ExportFormat.Bit));
                content = PartitionContent.Export(image, first, ExportFormat.Bit);
                ulong defaultLoad = arch == BootArch.ZynqMP ? 0xFFFFFFFFUL : 0;
                if (first.LoadAddress != defaultLoad)
                {
                    attrs.Add(Hex("load", first.LoadAddress));
                }
            }
            else if (asElf)
            {
                fileName = Unique(PartitionContent.SuggestFileName(first, ExportFormat.Elf));
                content = PartitionContent.ElfFor(arch, parts);
            }
            else
            {
                fileName = Unique(PartitionContent.SuggestFileName(first, ExportFormat.Raw));
                content = first.Data;
                if (parts.Count > 1)
                {
                    warnings.Add($"'{imageName}': only the first of {parts.Count} partitions was kept.");
                }

                if (first.LoadAddress != 0)
                {
                    attrs.Add(Hex("load", first.LoadAddress));
                }

                if (first.ExecAddress != 0)
                {
                    attrs.Add(Hex("startup", first.ExecAddress));
                }
            }

            if (first.IsBootloader)
            {
                attrs.Insert(0, new BifOption("bootloader", null, 0));
            }

            if (first.Offset is long off)
            {
                attrs.Add(Hex("offset", (ulong)off));
            }

            var dev = PA.GetDestinationDevice(arch, first.Attributes);
            if (!pl && dev != DestinationDevice.PS)
            {
                attrs.Add(new BifOption("destination_device", dev.ToString().ToLowerInvariant(), 0));
            }

            if ((PartitionOwner)PA.Get(first.Attributes, PA.OwnerShift, 3) == PartitionOwner.UBoot)
            {
                attrs.Add(new BifOption("partition_owner", "uboot", 0));
            }

            if (arch == BootArch.ZynqMP)
            {
                var cpu = (DestinationCpu)PA.Get(first.Attributes, PA.DestCpuShift, 0xF);
                if (cpu != DestinationCpu.None)
                {
                    attrs.Add(new BifOption("destination_cpu", BifBuilder.CpuName(cpu), 0));
                }

                uint el = PA.Get(first.Attributes, PA.ExceptionLevelShift, 3);
                if (el != 3)
                {
                    attrs.Add(new BifOption("exception_level", "el-" + el, 0));
                }

                if (PA.Get(first.Attributes, PA.TrustZoneShift, 1) != 0)
                {
                    attrs.Add(new BifOption("trustzone", null, 0));
                }

                if (PA.Get(first.Attributes, PA.EarlyHandoffShift, 1) != 0)
                {
                    attrs.Add(new BifOption("early_handoff", null, 0));
                }

                if (PA.Get(first.Attributes, PA.BigEndianShift, 1) != 0)
                {
                    attrs.Add(new BifOption("big_endian", null, 0));
                }

                if (PA.Get(first.Attributes, PA.HiVecShift, 1) != 0)
                {
                    attrs.Add(new BifOption("hivec", null, 0));
                }
            }

            files[fileName] = content;
            var entry = new BifEntry { File = fileName };
            entry.Attributes.AddRange(attrs);
            bif.Entries.Add(entry);
        }

        return new UnpackResult(bif, files, warnings);
    }

    /// <summary>Writes the files and boot.bif into a folder; returns the BIF path.</summary>
    public static string UnpackToFolder(BootImage image, string folder, out IReadOnlyList<string> warnings)
    {
        var r = Unpack(image);
        Directory.CreateDirectory(folder);
        foreach (var (name, bytes) in r.Files)
        {
            string path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        string bifPath = Path.Combine(folder, "boot.bif");
        File.WriteAllText(bifPath, r.Bif.ToString());
        warnings = r.Warnings;
        return bifPath;
    }

    private static BifOption Hex(string name, ulong value) =>
        new(name, "0x" + value.ToString("x", CultureInfo.InvariantCulture), 0);
}
