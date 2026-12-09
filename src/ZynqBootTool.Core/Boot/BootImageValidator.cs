using System.Globalization;
using ZynqBootTool.Core.Inputs;
using ZynqBootTool.Core.Payload;
using PA = ZynqBootTool.Core.Boot.PartitionAttributes;

namespace ZynqBootTool.Core.Boot;

public enum CheckSeverity
{
    Error,
    Warning,
    Info,
}

/// <summary>One finding of <see cref="BootImageValidator"/>. <see cref="Code"/> and <see cref="Args"/> let the UI
/// translate the message; <see cref="Message"/> is the English text.</summary>
public sealed record CheckIssue(CheckSeverity Severity, string Code, int? Partition, IReadOnlyList<string> Args)
{
    public string Message => string.Format(CultureInfo.InvariantCulture, BootImageValidator.Templates[Code], Args.Cast<object>().ToArray());

    public override string ToString() => $"{Severity.ToString().ToLowerInvariant()}: {Message}";
}

/// <summary>Checks a boot image for mistakes the BootROM or the FSBL would trip over.</summary>
public static class BootImageValidator
{
    /// <summary>Zynq-7000 BootROM limit for the FSBL copied to OCM (UG585, UG1283).</summary>
    public const int ZynqFsblLimit = 192 * 1024;

    /// <summary>ZynqMP OCM size: the CSU BootROM loads FSBL (and PMU firmware) there.</summary>
    public const int ZynqMPOcmSize = 256 * 1024;

    /// <summary>OCM area the ZynqMP FSBL uses: 0xFFFC0000–0xFFFE9FFF.</summary>
    public const int ZynqMPFsblRegion = 0x2A000;

    public const uint ZynqMPFsblAddress = 0xFFFC0000;

    /// <summary>PMU firmware RAM (UG1283: PMU image length 0–128 KB).</summary>
    public const int PmuLimit = 128 * 1024;

    /// <summary>English templates, also the list of codes. The UI has "Check_&lt;code&gt;" strings with the same arguments.</summary>
    public static readonly IReadOnlyDictionary<string, string> Templates = new Dictionary<string, string>
    {
        ["NoPartitions"] = "The image has no partitions.",
        ["Layout"] = "{0}",
        ["NoBootloader"] = "There is no bootloader (FSBL): the BootROM can't start this image. This is fine only for an image that other software loads.",
        ["FsblTooLarge"] = "The FSBL is {0}, more than the {1} the BootROM can load.",
        ["FsblOcmRegion"] = "The FSBL is {0}, the FSBL area of the OCM (0xFFFC0000–0xFFFE9FFF) holds {1}.",
        ["FsblLoadAddress"] = "The FSBL is loaded at {0}, but the BootROM copies it to {1}.",
        ["FsblEntry"] = "The FSBL entry point {0} is outside its code ({1}–{2}).",
        ["FsblCpu"] = "The FSBL can run only on A53-0, R5-0 or R5 lockstep, not on {0}.",
        ["HeaderCore"] = "The boot header starts the FSBL on {0}, but the bootloader partition is for {1}.",
        ["PmuTooLarge"] = "The PMU firmware is {0}, more than the {1} of PMU RAM.",
        ["EntryOutside"] = "\"{0}\": the entry point {1} is outside the loaded data.",
        ["Overlap"] = "\"{0}\" ({1}–{2}) overlaps \"{3}\" ({4}–{5}) in memory.",
        ["R5AArch64"] = "\"{0}\" is for {1} but marked AArch64: Cortex-R5 runs only 32-bit code.",
        ["BitstreamFamily"] = "\"{0}\" is a bitstream for {1}, which is not a {2} device.",
        ["BitstreamDevice"] = "\"{0}\" configures {1}.",
        ["Payload"] = "\"{0}\": {1}",
        ["SigningKeysMissing"] = "Partitions are to be authenticated, but the primary and secondary secret keys (PSK, SSK) are not given.",
        ["BootloaderNotSigned"] = "Partitions are authenticated, but the FSBL is not: bootgen refuses such an image, the chain of trust starts at the FSBL.",
        ["AesKeysMissing"] = "\"{0}\" is to be encrypted, but the AES key source or key file is missing.",
        ["TooManyImages"] = "{0} images, more than bootgen makes room for ({1}): the header tables grow, which the BootROM accepts.",
        ["Security"] = "The image uses encryption or authentication: after a rebuild signatures may no longer match.",
    };

    public static IReadOnlyList<CheckIssue> Validate(BootImage image)
    {
        var issues = new List<CheckIssue>();
        void Add(CheckSeverity s, string code, int? partition, params string[] args) => issues.Add(new CheckIssue(s, code, partition, args));

        var arch = image.Arch;
        var parts = image.Partitions;
        if (parts.Count == 0)
        {
            Add(CheckSeverity.Error, "NoPartitions", null);
            return issues;
        }

        try
        {
            BootImageWriter.ComputeLayout(image);
        }
        catch (BootImageException ex)
        {
            Add(CheckSeverity.Error, "Layout", null, ex.Message);
        }

        CheckBootloader(image, Add);

        if (image.PmuFirmware is { } pmu && pmu.Length > PmuLimit)
        {
            Add(CheckSeverity.Error, "PmuTooLarge", null, Size(pmu.Length), Size(PmuLimit));
        }

        // Entry points and CPU of executable images.
        var groups = image.GetImages();
        foreach (var (name, group) in groups)
        {
            var first = group[0];
            int index = parts.IndexOf(first);
            if (first.IsBootloader || first.IsRaw || IsPl(arch, first))
            {
                continue;
            }

            if (first.ExecAddress != 0
                && !group.Any(p => first.ExecAddress >= p.LoadAddress && first.ExecAddress < p.LoadAddress + (ulong)p.Data.Length))
            {
                Add(CheckSeverity.Warning, "EntryOutside", index, name, Hex(first.ExecAddress));
            }

            if (arch == BootArch.ZynqMP && first.ExecAddress != 0)
            {
                var cpu = Cpu(first);
                if (cpu is DestinationCpu.R5Core0 or DestinationCpu.R5Core1 or DestinationCpu.R5Lockstep
                    && PA.Get(first.Attributes, PA.ExecState32Shift, 1) == 0)
                {
                    Add(CheckSeverity.Warning, "R5AArch64", index, name, CpuName(cpu));
                }
            }
        }

        CheckOverlaps(image, Add);

        // Contents: bitstream device, uImage/FIT/DTB integrity.
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (IsPl(arch, p) && !p.IsRaw)
            {
                if (BitstreamDevice.FromPartitionData(p.Data) is { } device)
                {
                    if (device.Family is { } family && family != arch)
                    {
                        Add(CheckSeverity.Error, "BitstreamFamily", i, p.ImageName, device.ToString(), ArchName(arch));
                    }
                    else
                    {
                        Add(CheckSeverity.Info, "BitstreamDevice", i, p.ImageName, device.ToString());
                    }
                }

                continue;
            }

            if (PayloadInspector.Inspect(arch, p) is { } info)
            {
                foreach (var problem in info.Problems)
                {
                    Add(CheckSeverity.Error, "Payload", i, p.ImageName, problem);
                }
            }
        }

        int reserved = BootLayout.ReservedImageHeaders(arch);
        if (groups.Count > reserved)
        {
            Add(CheckSeverity.Info, "TooManyImages", null, groups.Count.ToString(CultureInfo.InvariantCulture), reserved.ToString(CultureInfo.InvariantCulture));
        }

        if (image.UsesSecurity)
        {
            Add(CheckSeverity.Warning, "Security", null);
        }

        var generated = image.Partitions.Where(p => !p.IsRaw).ToList();
        if (generated.Any(p => PA.IsAuthenticated(p.Attributes)))
        {
            if (image.Security?.PrimaryKey is null || image.Security.SecondaryKey is null)
            {
                Add(CheckSeverity.Error, "SigningKeysMissing", null);
            }

            if (image.Bootloader is { IsRaw: false } boot && !PA.IsAuthenticated(boot.Attributes))
            {
                Add(CheckSeverity.Error, "BootloaderNotSigned", image.Partitions.IndexOf(boot));
            }
        }

        foreach (var p in generated.Where(p => p.Encrypt))
        {
            bool keys = image.Security is { KeySource: not Secure.AesKeySource.None } sec && (arch == BootArch.Zynq ? sec.AesKeys is not null : p.AesKeys is not null);
            if (!keys)
            {
                Add(CheckSeverity.Error, "AesKeysMissing", image.Partitions.IndexOf(p), p.ImageName);
            }
        }

        return issues;
    }

    private static void CheckBootloader(BootImage image, Action<CheckSeverity, string, int?, string[]> add)
    {
        var arch = image.Arch;
        int index = image.Partitions.FindIndex(p => p.IsBootloader);
        if (index < 0)
        {
            add(CheckSeverity.Warning, "NoBootloader", null, Array.Empty<string>());
            return;
        }

        var boot = image.Partitions[index];
        if (boot.IsRaw)
        {
            return;
        }

        long size = boot.Data.Length;
        ulong load = boot.LoadAddress;
        if (arch == BootArch.Zynq)
        {
            if (size > ZynqFsblLimit)
            {
                add(CheckSeverity.Error, "FsblTooLarge", index, new[] { Size(size), Size(ZynqFsblLimit) });
            }

            if (load != 0)
            {
                add(CheckSeverity.Warning, "FsblLoadAddress", index, new[] { Hex(load), Hex(0) });
            }
        }
        else
        {
            long total = size + (image.PmuFirmware?.Length ?? 0);
            if (total > ZynqMPOcmSize)
            {
                add(CheckSeverity.Error, "FsblTooLarge", index, new[] { Size(total), Size(ZynqMPOcmSize) });
            }
            else if (size > ZynqMPFsblRegion)
            {
                add(CheckSeverity.Warning, "FsblOcmRegion", index, new[] { Size(size), Size(ZynqMPFsblRegion) });
            }

            if (load != ZynqMPFsblAddress)
            {
                add(CheckSeverity.Warning, "FsblLoadAddress", index, new[] { Hex(load), Hex(ZynqMPFsblAddress) });
            }

            var cpu = Cpu(boot);
            if (cpu is not (DestinationCpu.None or DestinationCpu.A53Core0 or DestinationCpu.R5Core0 or DestinationCpu.R5Lockstep))
            {
                add(CheckSeverity.Error, "FsblCpu", index, new[] { CpuName(cpu) });
            }
            else if (cpu != DestinationCpu.None)
            {
                uint core = (image.Header.Attributes >> 10) & 3;
                bool a32 = PA.Get(boot.Attributes, PA.ExecState32Shift, 1) != 0;
                uint expected = cpu switch
                {
                    DestinationCpu.A53Core0 => a32 ? 1u : 2u,
                    DestinationCpu.R5Core0 => 0u,
                    _ => 3u,
                };
                if (core != expected)
                {
                    add(CheckSeverity.Warning, "HeaderCore", index, new[] { CoreName(core), CoreName(expected) });
                }
            }
        }

        if (boot.ExecAddress < load || boot.ExecAddress >= load + (ulong)size)
        {
            add(CheckSeverity.Error, "FsblEntry", index, new[] { Hex(boot.ExecAddress), Hex(load), Hex(load + (ulong)size - 1) });
        }
    }

    /// <summary>Memory ranges of partitions the FSBL loads must not overlap.</summary>
    private static void CheckOverlaps(BootImage image, Action<CheckSeverity, string, int?, string[]> add)
    {
        var arch = image.Arch;
        var ranges = new List<(int Index, string Name, ulong Start, ulong End)>();
        for (int i = 0; i < image.Partitions.Count; i++)
        {
            var p = image.Partitions[i];
            if (IsPl(arch, p) || p.IsRaw || p.LoadAddress == 0xFFFFFFFF || p.Data.Length == 0
                || (PartitionOwner)PA.Get(p.Attributes, PA.OwnerShift, 3) == PartitionOwner.UBoot)
            {
                continue;
            }

            ranges.Add((i, p.ImageName, p.LoadAddress, p.LoadAddress + (ulong)p.Data.Length));
        }

        for (int a = 0; a < ranges.Count; a++)
        {
            for (int b = a + 1; b < ranges.Count; b++)
            {
                var x = ranges[a];
                var y = ranges[b];
                if (x.Start < y.End && y.Start < x.End)
                {
                    add(CheckSeverity.Warning, "Overlap", y.Index, new[]
                    {
                        x.Name, Hex(x.Start), Hex(x.End - 1), y.Name, Hex(y.Start), Hex(y.End - 1),
                    });
                }
            }
        }
    }

    private static bool IsPl(BootArch arch, BootPartition p) => PA.GetDestinationDevice(arch, p.Attributes) == DestinationDevice.PL;

    private static DestinationCpu Cpu(BootPartition p) => (DestinationCpu)PA.Get(p.Attributes, PA.DestCpuShift, 0xF);

    private static string CpuName(DestinationCpu cpu) => Bif.BifBuilder.CpuName(cpu).ToUpperInvariant();

    private static string CoreName(uint core) => core switch
    {
        0 => "R5-0",
        1 => "A53-0 (AArch32)",
        2 => "A53-0 (AArch64)",
        _ => "R5 lockstep",
    };

    private static string ArchName(BootArch arch) => arch == BootArch.Zynq ? "Zynq-7000" : "Zynq UltraScale+";

    private static string Hex(ulong v) => "0x" + v.ToString(v > uint.MaxValue ? "X16" : "X8", CultureInfo.InvariantCulture);

    private static string Size(long bytes) =>
        bytes >= 1024 && bytes % 1024 == 0
            ? (bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB"
            : (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
}
