using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Inputs;
using PA = ZynqBootTool.Core.Boot.PartitionAttributes;

namespace ZynqBootTool.Core.Bif;

/// <summary>Builds a <see cref="BootImage"/> from a BIF the way bootgen does for non-secure images.</summary>
public static class BifBuilder
{
    private static readonly string[] Unsupported =
    {
        "encryption", "authentication", "checksum", "aeskeyfile", "ppkfile", "pskfile", "spkfile", "sskfile",
        "spksignature", "headersignature", "bootimage", "keysrc_encryption", "auth_params", "bh_keyfile",
        "bh_key_iv", "puf_file", "familykey", "split", "xip_mode", "alignment", "reserve", "partition_num",
        "bh_keyfile", "blocks", "pid", "spk_select", "keysrc", "bhsignature", "udf_data", "udf_bh",
    };

    private static readonly string[] Known =
    {
        "bootloader", "pmufw_image", "init", "fsbl_config", "boot_device", "load", "startup", "offset",
        "destination_device", "destination_cpu", "exception_level", "trustzone", "partition_owner",
        "early_handoff", "big_endian", "hivec",
    };

    private static readonly Dictionary<string, uint> BootDevices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qspi32"] = 1, ["qspi24"] = 2, ["nand"] = 3, ["sd0"] = 4, ["sd1"] = 5, ["sd-ls"] = 6,
        ["mmc"] = 7, ["usb0"] = 8, ["ethernet"] = 9, ["pcie"] = 10, ["sata"] = 11,
    };

    /// <summary>Names for BIF values of destination_cpu.</summary>
    public static readonly IReadOnlyDictionary<string, DestinationCpu> CpuNames = new Dictionary<string, DestinationCpu>(StringComparer.OrdinalIgnoreCase)
    {
        ["a53-0"] = DestinationCpu.A53Core0, ["a53-1"] = DestinationCpu.A53Core1, ["a53-2"] = DestinationCpu.A53Core2,
        ["a53-3"] = DestinationCpu.A53Core3, ["r5-0"] = DestinationCpu.R5Core0, ["r5-1"] = DestinationCpu.R5Core1,
        ["r5-lockstep"] = DestinationCpu.R5Lockstep, ["pmu"] = DestinationCpu.Pmu, ["none"] = DestinationCpu.None,
    };

    /// <summary>BIF value for a destination CPU (inverse of <see cref="CpuNames"/>).</summary>
    public static string CpuName(DestinationCpu cpu) => CpuNames.First(kv => kv.Value == cpu).Key;

    /// <summary>Builds from BIF text. <paramref name="readFile"/> resolves a file name from the BIF (relative paths are the caller's business).</summary>
    public static BootImage Build(BifDocument doc, BootArch arch, Func<string, byte[]> readFile, List<string>? log = null)
    {
        log ??= new List<string>();
        var image = BootImage.CreateEmpty(arch);
        IReadOnlyList<RegisterInit>? regInit = null;
        bool bootIs64 = true;
        DestinationCpu bootCpu = DestinationCpu.None;

        foreach (var e in doc.Entries)
        {
            foreach (var a in e.Attributes)
            {
                if (Unsupported.Contains(a.Name, StringComparer.OrdinalIgnoreCase))
                {
                    throw new BootImageException($"BIF line {a.Line}: '{a.Name}' is not supported (security features and advanced placement are not implemented)");
                }

                if (!Known.Contains(a.Name, StringComparer.OrdinalIgnoreCase))
                {
                    throw new BootImageException($"BIF line {a.Line}: unknown attribute '{a.Name}'");
                }
            }

            if (e.Has("init"))
            {
                regInit = RegisterInitFile.Parse(System.Text.Encoding.UTF8.GetString(readFile(Need(e))));
                continue;
            }

            if (e.Has("fsbl_config"))
            {
                // Deprecated in bootgen and ignored by it: the core follows destination_cpu of the bootloader.
                log.Add($"BIF line {e.Line}: fsbl_config is ignored (as bootgen does); use destination_cpu on the bootloader");
                continue;
            }

            if (e.Has("boot_device"))
            {
                string v = e.Get("boot_device")!.Value ?? e.File ?? "";
                if (!BootDevices.TryGetValue(v, out uint dev))
                {
                    throw new BootImageException($"BIF line {e.Line}: unknown boot_device '{v}'");
                }

                image.BootDevice = dev;
                continue;
            }

            string file = Need(e);
            byte[] content = readFile(file);
            string name = Path.GetFileName(file.Replace('\\', '/'));

            if (e.Has("pmufw_image"))
            {
                if (arch != BootArch.ZynqMP)
                {
                    throw new BootImageException($"BIF line {e.Line}: pmufw_image exists only on ZynqMP");
                }

                image.PmuFirmware = ElfFile.IsElf(content) ? ElfFile.Parse(content).Combine().Data : content;
                log.Add($"{name}: PMU firmware, {image.PmuFirmware.Length} bytes");
                continue;
            }

            var parts = MakePartitions(e, arch, name, content, out bool is64);
            if (e.Has("bootloader"))
            {
                bootIs64 = is64;
                bootCpu = arch == BootArch.ZynqMP ? (DestinationCpu)PA.Get(parts[0].Attributes, PA.DestCpuShift, 0xF) : DestinationCpu.None;
            }

            foreach (var p in parts)
            {
                log.Add($"{p.ImageName}: {p.Data.Length} bytes, load 0x{p.LoadAddress:X}, exec 0x{p.ExecAddress:X}");
                image.Partitions.Add(p);
            }
        }

        // A bootloader listed after other partitions goes first, as bootgen does.
        var boot = image.Partitions.FirstOrDefault(p => p.IsBootloader);
        if (boot is not null && image.Partitions[0] != boot)
        {
            image.Partitions.Remove(boot);
            image.Partitions.Insert(0, boot);
        }

        if (arch == BootArch.ZynqMP)
        {
            uint core = bootCpu switch
            {
                DestinationCpu.A53Core0 => bootIs64 ? 2u : 1u,
                DestinationCpu.R5Core0 => 0u,
                DestinationCpu.R5Lockstep => 3u,
                DestinationCpu.None => 2u,
                _ => throw new BootImageException("The FSBL can run on A53-0 or R5-0 only"),
            };
            image.Header = BootHeader.CreateDefault(arch, core << 10);
        }

        if (regInit is not null)
        {
            image.Header.SetRegisterInit(arch, regInit);
        }

        return image;
    }

    /// <summary>Builds from a BIF file on disk; paths are relative to the BIF's folder.</summary>
    public static BootImage BuildFromFile(string bifPath, BootArch arch, List<string>? log = null)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(bifPath)) ?? ".";
        var doc = BifDocument.Parse(File.ReadAllText(bifPath));
        return Build(doc, arch, f => ReadRelative(dir, f), log);
    }

    public static byte[] ReadRelative(string dir, string file)
    {
        string path = Path.IsPathRooted(file) ? file : Path.Combine(dir, file);
        if (!File.Exists(path))
        {
            throw new BootImageException($"File not found: {path}");
        }

        return File.ReadAllBytes(path);
    }

    /// <summary>Partitions for one BIF entry (one image).</summary>
    public static List<BootPartition> MakePartitions(BifEntry e, BootArch arch, string name, byte[] content, out bool is64)
    {
        bool bootloader = e.Has("bootloader");
        ulong? load = e.Get("load") is { Value: { } lv } ? BifDocument.ParseNumber(lv, e.Line) : null;
        ulong? startup = e.Get("startup") is { Value: { } sv } ? BifDocument.ParseNumber(sv, e.Line) : null;
        long? offset = e.Get("offset") is { Value: { } ov } ? (long)BifDocument.ParseNumber(ov, e.Line) : null;
        var devAttr = e.Get("destination_device")?.Value;
        DestinationDevice? device = devAttr is null ? null : devAttr.ToLowerInvariant() switch
        {
            "ps" => DestinationDevice.PS,
            "pl" => DestinationDevice.PL,
            "none" => DestinationDevice.None,
            "int" => DestinationDevice.Internal,
            _ => throw new BootImageException($"BIF line {e.Line}: unknown destination_device '{devAttr}'"),
        };

        var parts = new List<BootPartition>();
        is64 = false;
        bool bitstream = BitstreamFile.IsBitFile(content) ||
                         (device == DestinationDevice.PL && !ElfFile.IsElf(content) && BitstreamFile.HasBigEndianSyncWord(content));
        bool elf = ElfFile.IsElf(content);

        if (elf)
        {
            var f = ElfFile.Parse(content);
            is64 = f.Is64;
            if (bootloader)
            {
                var (addr, data) = f.Combine();
                parts.Add(new BootPartition { Data = data, LoadAddress = addr, ExecAddress = startup ?? f.Entry });
            }
            else
            {
                for (int i = 0; i < f.Segments.Count; i++)
                {
                    var seg = f.Segments[i];
                    parts.Add(new BootPartition
                    {
                        Data = seg.Data,
                        LoadAddress = seg.PhysicalAddress,
                        ExecAddress = i == 0 ? startup ?? f.Entry : 0,
                    });
                }
            }
        }
        else if (bitstream)
        {
            if (bootloader)
            {
                throw new BootImageException($"BIF line {e.Line}: a bitstream can't be the bootloader");
            }

            parts.Add(new BootPartition
            {
                Data = BitstreamFile.ToPartitionData(content, arch),
                LoadAddress = load ?? (arch == BootArch.ZynqMP ? 0xFFFFFFFFUL : 0),
                ExecAddress = 0,
            });
            device = DestinationDevice.PL;
        }
        else
        {
            if (content.Length == 0)
            {
                throw new BootImageException($"BIF line {e.Line}: {name} is empty");
            }

            parts.Add(new BootPartition { Data = content, LoadAddress = load ?? 0, ExecAddress = startup ?? 0 });
        }

        uint attributes = arch == BootArch.Zynq ? ZynqAttributes(e, device) : ZynqMPAttributes(e, device, elf && !is64);
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            p.ImageName = name;
            p.Attributes = attributes;
            p.IsBootloader = bootloader;
            p.StartsImage = i == 0;
            p.Offset = i == 0 ? offset : null;
            p.SourceFile = name;
        }

        return parts;
    }

    private static uint ZynqAttributes(BifEntry e, DestinationDevice? device)
    {
        uint a = 0;
        a = PA.SetDestinationDevice(BootArch.Zynq, a, device ?? DestinationDevice.PS);
        a = PA.Set(a, PA.OwnerShift, 3, (uint)Owner(e));
        return a;
    }

    private static uint ZynqMPAttributes(BifEntry e, DestinationDevice? device, bool elf32)
    {
        uint a = 0;
        a = PA.SetDestinationDevice(BootArch.ZynqMP, a, device ?? DestinationDevice.PS);
        if (e.Get("destination_cpu")?.Value is { } cpu)
        {
            if (!CpuNames.TryGetValue(cpu, out var c))
            {
                throw new BootImageException($"BIF line {e.Line}: unknown destination_cpu '{cpu}'");
            }

            a = PA.Set(a, PA.DestCpuShift, 0xF, (uint)c);
        }

        uint el = 3;
        if (e.Get("exception_level")?.Value is { } elText)
        {
            el = elText.ToLowerInvariant() switch
            {
                "el-0" => 0,
                "el-1" => 1,
                "el-2" => 2,
                "el-3" => 3,
                _ => throw new BootImageException($"BIF line {e.Line}: unknown exception_level '{elText}'"),
            };
        }

        a = PA.Set(a, PA.ExceptionLevelShift, 3, el);
        if (elf32)
        {
            a = PA.Set(a, PA.ExecState32Shift, 1, 1);
        }

        if (e.Get("trustzone") is { } tz)
        {
            bool secure = tz.Value is null || tz.Value.Equals("secure", StringComparison.OrdinalIgnoreCase);
            if (tz.Value is not null && !secure && !tz.Value.Equals("nonsecure", StringComparison.OrdinalIgnoreCase))
            {
                throw new BootImageException($"BIF line {e.Line}: trustzone must be 'secure' or 'nonsecure'");
            }

            a = PA.Set(a, PA.TrustZoneShift, 1, secure ? 1u : 0u);
        }

        a = PA.Set(a, PA.OwnerShift, 3, (uint)Owner(e));
        if (e.Has("early_handoff"))
        {
            a = PA.Set(a, PA.EarlyHandoffShift, 1, 1);
        }

        if (e.Has("big_endian"))
        {
            a = PA.Set(a, PA.BigEndianShift, 1, 1);
        }

        if (e.Has("hivec"))
        {
            a = PA.Set(a, PA.HiVecShift, 1, 1);
        }

        return a;
    }

    private static PartitionOwner Owner(BifEntry e) => e.Get("partition_owner")?.Value?.ToLowerInvariant() switch
    {
        null or "fsbl" => PartitionOwner.Fsbl,
        "uboot" => PartitionOwner.UBoot,
        var v => throw new BootImageException($"BIF line {e.Line}: unknown partition_owner '{v}'"),
    };

    private static string Need(BifEntry e) =>
        e.File ?? throw new BootImageException($"BIF line {e.Line}: a file name is expected");
}
