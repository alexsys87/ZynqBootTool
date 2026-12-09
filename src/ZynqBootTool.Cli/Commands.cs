using System.Globalization;
using System.Text;
using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Compare;
using ZynqBootTool.Core.Secure;
using ZynqBootTool.Core.Payload;

namespace ZynqBootTool.Cli;

/// <summary>Helpers shared by the commands.</summary>
internal static class Common
{
    public static readonly OptionSpec Arch = new(new[] { "-a", "--arch" }, "ARCH", "zynq or zynqmp (default: detected from the image)");
    public static readonly OptionSpec Out = new(new[] { "-o", "--out" }, "FILE", "write the changed image here");
    public static readonly OptionSpec InPlace = new(new[] { "--in-place" }, null, "overwrite the input image instead of -o");
    public static readonly OptionSpec Partition = new(new[] { "-p", "--partition" }, "SEL", "partition: index from 'list' or image name");
    public static readonly OptionSpec NoCheck = new(new[] { "--no-check" }, null, "don't print the image checks after the change");

    public static string Inv(FormattableString s) => FormattableString.Invariant(s);

    public static BootArch? ArchOf(ParsedArgs a) => a.Get("arch")?.ToLowerInvariant() switch
    {
        null => null,
        "zynq" => BootArch.Zynq,
        "zynqmp" => BootArch.ZynqMP,
        var v => throw new UsageException($"--arch {v}: use zynq or zynqmp"),
    };

    public static string Input(ParsedArgs a, string what = "boot image")
    {
        if (a.Positional.Count != 1)
        {
            throw new UsageException($"expected one {what}");
        }

        return a.Positional[0];
    }

    public static ReadResult Load(ParsedArgs a) => BootImageReader.Read(File.ReadAllBytes(Input(a)), ArchOf(a));

    /// <summary>Writes the image to -o or, with --in-place, over the input; prints problems the change left.</summary>
    public static int Save(ParsedArgs a, BootImage image, CliContext ctx)
    {
        string target = a.Get("out") ?? (a.Has("in-place") ? Input(a) : throw new UsageException("give -o FILE or --in-place"));
        var result = BootImageWriter.Write(image);
        string temp = target + ".tmp";
        File.WriteAllBytes(temp, result.Bytes);
        File.Move(temp, target, overwrite: true);
        foreach (var w in result.Warnings)
        {
            ctx.Err.WriteLine("warning: " + w);
        }

        if (!a.Has("no-check"))
        {
            foreach (var issue in BootImageValidator.Validate(image).Where(i => i.Severity != CheckSeverity.Info))
            {
                ctx.Err.WriteLine(issue);
            }
        }

        ctx.Out.WriteLine(Inv($"written {target} ({result.Bytes.Length} bytes)"));
        return 0;
    }

    /// <summary>A partition by index or image name (first partition of the image).</summary>
    public static BootPartition Select(BootImage image, string selector)
    {
        if (int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            return index >= 0 && index < image.Partitions.Count
                ? image.Partitions[index]
                : throw new CliException(Inv($"no partition {index} (the image has {image.Partitions.Count})"));
        }

        var groups = image.GetImages().Where(g => string.Equals(g.Name, selector, StringComparison.OrdinalIgnoreCase)).ToList();
        return groups.Count switch
        {
            0 => throw new CliException($"no image named '{selector}' (see '{Cli.ToolName} list')"),
            1 => groups[0].Partitions[0],
            _ => throw new CliException($"{groups.Count} images are named '{selector}': select one by index"),
        };
    }

    /// <summary>Device trees picked by "SEL" or "SEL:fit-image"; all of them when no selector is given.</summary>
    public static IReadOnlyList<DeviceTreeLocation> SelectTrees(BootImage image, string? selector)
    {
        var all = DeviceTrees.Find(image);
        if (all.Count == 0)
        {
            throw new CliException("the image has no device tree (DTB partition or flat_dt image in a FIT)");
        }

        if (selector is null)
        {
            return all;
        }

        string? fitName = null;
        int colon = selector.LastIndexOf(':');
        if (colon > 0)
        {
            fitName = selector[(colon + 1)..];
            selector = selector[..colon];
        }

        var p = Select(image, selector);
        var found = all.Where(t => t.Partition == p && (fitName is null || t.FitImage == fitName)).ToList();
        return found.Count > 0 ? found : throw new CliException($"no device tree in '{selector}'{(fitName is null ? "" : ":" + fitName)}");
    }

    public static DeviceTreeLocation SingleTree(BootImage image, string? selector)
    {
        var trees = SelectTrees(image, selector);
        return trees.Count == 1
            ? trees[0]
            : throw new CliException("several device trees: choose one with -p (" + string.Join(", ", trees.Select(Describe)) + ")");
    }

    public static string Describe(DeviceTreeLocation t) => t.FitImage is null ? t.Partition.ImageName : t.Partition.ImageName + ":" + t.FitImage;

    public static string Hex(ulong v) => "0x" + v.ToString(v > uint.MaxValue ? "X16" : "X8", CultureInfo.InvariantCulture);
}

internal sealed class BuildCommand : Command
{
    public override string Name => "build";
    public override string Summary => "build a boot image from a BIF (bootgen syntax)";
    public override string Arguments => "<boot.bif>";
    public override string Details => "Same as: zynqboottool-cli -arch ARCH -image boot.bif -o BOOT.BIN -w on";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        new OptionSpec(new[] { "-a", "--arch" }, "ARCH", "zynq (default) or zynqmp"),
        new OptionSpec(new[] { "-o", "--out" }, "FILE", "output file (default: BOOT.BIN next to the BIF)"),
        new OptionSpec(new[] { "-v", "--verbose" }, null, "print the partitions and the layout"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        string bif = Common.Input(a, "BIF file");
        var arch = Common.ArchOf(a) ?? BootArch.Zynq;
        string output = a.Get("out") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(bif)) ?? ".", "BOOT.BIN");
        var log = new List<string>();
        var image = BifBuilder.BuildFromFile(bif, arch, log);
        var result = BootImageWriter.Write(image);
        File.WriteAllBytes(output, result.Bytes);
        if (a.Has("verbose"))
        {
            foreach (var l in log)
            {
                ctx.Out.WriteLine(l);
            }

            foreach (var r in result.Layout)
            {
                ctx.Out.WriteLine(Common.Inv($"0x{r.Offset:X8} {r.Length,10}  {r.Name}"));
            }
        }

        foreach (var w in result.Warnings)
        {
            ctx.Err.WriteLine("warning: " + w);
        }

        foreach (var issue in BootImageValidator.Validate(image).Where(i => i.Severity != CheckSeverity.Info))
        {
            ctx.Err.WriteLine(issue);
        }

        ctx.Out.WriteLine(Common.Inv($"written {output} ({result.Bytes.Length} bytes)"));
        return 0;
    }
}

internal sealed class InfoCommand : Command
{
    public override string Name => "info";
    public override string Summary => "headers, partition contents (DTB, FIT, uImage, bitstream) and checks";
    public override string Arguments => "<BOOT.BIN>";
    public override IReadOnlyList<OptionSpec> Options { get; } = new[] { Common.Arch };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var r = Common.Load(a);
        ctx.Out.Write(BootImageReport.Describe(r));
        var image = r.Image;
        ctx.Out.WriteLine();
        ctx.Out.WriteLine("CONTENTS");
        for (int i = 0; i < image.Partitions.Count; i++)
        {
            var p = image.Partitions[i];
            var info = PayloadInspector.Inspect(image.Arch, p);
            ctx.Out.WriteLine(Common.Inv($"  #{i} {p.ImageName}: {info?.Title ?? PartitionContent.Detect(image.Arch, p).ToString()}"));
            if (info is not null)
            {
                foreach (var line in info.Details.TrimEnd().Split('\n'))
                {
                    ctx.Out.WriteLine("      " + line.TrimEnd('\r'));
                }
            }
        }

        var issues = BootImageValidator.Validate(image);
        ctx.Out.WriteLine();
        ctx.Out.WriteLine("CHECKS");
        if (issues.Count == 0)
        {
            ctx.Out.WriteLine("  no problems found");
        }

        foreach (var issue in issues)
        {
            ctx.Out.WriteLine("  " + issue);
        }

        return 0;
    }
}

internal sealed class ListCommand : Command
{
    public override string Name => "list";
    public override string Summary => "table of partitions (index, image, type, offset, size, addresses)";
    public override string Arguments => "<BOOT.BIN>";
    public override IReadOnlyList<OptionSpec> Options { get; } = new[] { Common.Arch };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        var positions = BootImageWriter.ComputeLayout(image).Positions;
        ctx.Out.WriteLine(image.Arch == BootArch.Zynq ? "Zynq-7000" : "Zynq UltraScale+ MPSoC");
        ctx.Out.WriteLine(Common.Inv($"{"#",3}  {"image",-24} {"type",-11} {"offset",-10} {"size",9}  {"load",-18} {"entry",-18} attributes"));
        for (int i = 0; i < image.Partitions.Count; i++)
        {
            var p = image.Partitions[i];
            string name = (p.StartsImage || i == 0 ? "" : "  ") + p.ImageName;
            ctx.Out.WriteLine(Common.Inv(
                $"{i,3}  {name,-24} {PartitionContent.Detect(image.Arch, p),-11} {Common.Hex((ulong)positions[i]),-10} {p.Data.Length,9}  {Common.Hex(p.LoadAddress),-18} {Common.Hex(p.ExecAddress),-18} 0x{p.Attributes:X8}"));
        }

        if (image.PmuFirmware is { } pmu)
        {
            ctx.Out.WriteLine(Common.Inv($"PMU firmware: {pmu.Length} bytes (loaded with the bootloader)"));
        }

        return 0;
    }
}

internal sealed class CheckCommand : Command
{
    public override string Name => "check";
    public override string Summary => "check an image (sizes, addresses, CPU, bitstream device, DTB/FIT/uImage integrity)";
    public override string Arguments => "<BOOT.BIN> | --bif <boot.bif>";
    public override string Details => "Exit code 1 when an error is found (with --strict also for warnings).";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        new OptionSpec(new[] { "--bif" }, "FILE", "check the image a BIF would build, without writing it"),
        new OptionSpec(new[] { "--strict" }, null, "treat warnings as errors"),
        new OptionSpec(new[] { "-q", "--quiet" }, null, "print only errors and warnings"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        BootImage image;
        if (a.Get("bif") is { } bif)
        {
            image = BifBuilder.BuildFromFile(bif, Common.ArchOf(a) ?? BootArch.Zynq);
        }
        else
        {
            var r = Common.Load(a);
            image = r.Image;
            foreach (var w in image.Warnings)
            {
                ctx.Out.WriteLine("warning: " + w);
            }
        }

        var issues = BootImageValidator.Validate(image);
        foreach (var issue in issues.Where(i => !a.Has("quiet") || i.Severity != CheckSeverity.Info))
        {
            ctx.Out.WriteLine(issue);
        }

        int errors = issues.Count(i => i.Severity == CheckSeverity.Error);
        int warnings = issues.Count(i => i.Severity == CheckSeverity.Warning);
        ctx.Out.WriteLine(Common.Inv($"{errors} error(s), {warnings} warning(s)"));
        return errors > 0 || (a.Has("strict") && warnings > 0) ? 1 : 0;
    }
}

internal sealed class UnpackCommand : Command
{
    public override string Name => "unpack";
    public override string Summary => "write the partitions and a boot.bif that rebuilds the image";
    public override string Arguments => "<BOOT.BIN>";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        new OptionSpec(new[] { "-o", "--out" }, "DIR", "output folder (default: <image name>_unpacked)"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        string input = Common.Input(a);
        var image = Common.Load(a).Image;
        string dir = a.Get("out") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input)) ?? ".", Path.GetFileNameWithoutExtension(input) + "_unpacked");
        string bif = BifUnpacker.UnpackToFolder(image, dir, out var warnings);
        foreach (var w in warnings)
        {
            ctx.Err.WriteLine("warning: " + w);
        }

        ctx.Out.WriteLine("written " + bif);
        ctx.Out.WriteLine(Common.Inv($"rebuild: {Cli.ToolName} -arch {(image.Arch == BootArch.Zynq ? "zynq" : "zynqmp")} -image \"{bif}\" -o BOOT.BIN -w on"));
        return 0;
    }
}

internal sealed class ExtractCommand : Command
{
    public override string Name => "extract";
    public override string Summary => "save a partition (or the PMU firmware) as raw data, ELF or bitstream";
    public override string Arguments => "<BOOT.BIN>";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        Common.Partition,
        new OptionSpec(new[] { "--pmu" }, null, "extract the PMU firmware (ZynqMP) instead of a partition"),
        new OptionSpec(new[] { "-f", "--format" }, "FMT", "raw, elf, bit or bin (bitstream payload); default by type"),
        new OptionSpec(new[] { "-o", "--out" }, "FILE", "output file (default: name from the image)"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        string? format = a.Get("format")?.ToLowerInvariant();
        if (a.Has("pmu"))
        {
            var pmu = image.PmuFirmware ?? throw new CliException("the image has no PMU firmware");
            bool raw = format is "raw" or "bin";
            string target = a.Get("out") ?? (raw ? "pmufw.bin" : "pmufw.elf");
            File.WriteAllBytes(target, raw ? pmu : PartitionContent.PmuElf(pmu));
            ctx.Out.WriteLine("written " + target);
            return 0;
        }

        var p = Common.Select(image, a.Require("partition", "the partition"));
        var formats = PartitionContent.FormatsFor(image.Arch, p);
        var chosen = format switch
        {
            null => formats[0],
            "raw" => ExportFormat.Raw,
            "elf" => ExportFormat.Elf,
            "bit" => ExportFormat.Bit,
            "bin" => ExportFormat.BitstreamBin,
            _ => throw new UsageException($"--format {format}: use raw, elf, bit or bin"),
        };
        if ((chosen is ExportFormat.Bit or ExportFormat.BitstreamBin) && PartitionContent.Detect(image.Arch, p) != PartitionKind.Bitstream)
        {
            throw new CliException($"'{p.ImageName}' is not a bitstream");
        }

        string file = a.Get("out") ?? PartitionContent.SuggestFileName(p, chosen);
        var bytes = PartitionContent.Export(image, p, chosen);
        File.WriteAllBytes(file, bytes);
        ctx.Out.WriteLine(Common.Inv($"written {file} ({bytes.Length} bytes, {chosen.ToString().ToLowerInvariant()})"));
        return 0;
    }
}

internal sealed class ReplaceCommand : Command
{
    public override string Name => "replace";
    public override string Summary => "replace the data of an image (ELF, bitstream or binary) or the PMU firmware";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details => "Name, attributes, bootloader flag and fixed offset stay; addresses come from an ELF file.";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch, Common.Partition,
        new OptionSpec(new[] { "--pmu" }, null, "replace the PMU firmware (ZynqMP)"),
        new OptionSpec(new[] { "-i", "--input" }, "FILE", "new data"),
        Common.Out, Common.InPlace, Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        string file = a.Require("input", "the new file");
        var content = File.ReadAllBytes(file);
        if (a.Has("pmu"))
        {
            BootImageEditor.SetPmuFirmware(image, content);
        }
        else
        {
            var p = Common.Select(image, a.Require("partition", "the partition"));
            var parts = BootImageEditor.ReplaceImage(image, p, content, file);
            ctx.Out.WriteLine(Common.Inv($"{parts[0].ImageName}: {parts.Count} partition(s) from {Path.GetFileName(file)}"));
        }

        return Common.Save(a, image, ctx);
    }
}

internal sealed class AddCommand : Command
{
    public override string Name => "add";
    public override string Summary => "add a file as a new image (options as in a BIF)";
    public override string Arguments => "<BOOT.BIN>";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        new OptionSpec(new[] { "-i", "--input" }, "FILE", "file to add"),
        new OptionSpec(new[] { "--after" }, "SEL", "insert after this image (default: at the end)"),
        new OptionSpec(new[] { "--bootloader" }, null, "the file is the FSBL"),
        new OptionSpec(new[] { "--load" }, "ADDR", "load address (binary files)"),
        new OptionSpec(new[] { "--startup" }, "ADDR", "entry address"),
        new OptionSpec(new[] { "--offset" }, "OFF", "fixed offset in the image"),
        new OptionSpec(new[] { "--pl" }, null, "destination is the PL (bitstream in a .bin file)"),
        new OptionSpec(new[] { "--cpu" }, "CPU", "destination CPU: a53-0..3, r5-0, r5-1, r5-lockstep (ZynqMP)"),
        new OptionSpec(new[] { "--el" }, "N", "exception level 0..3 (ZynqMP, default 3)"),
        new OptionSpec(new[] { "--trustzone" }, null, "secure world (ZynqMP)"),
        new OptionSpec(new[] { "--uboot" }, null, "partition_owner=uboot: U-Boot loads it, not the FSBL"),
        Common.Out, Common.InPlace, Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        string file = a.Require("input", "the file");
        DestinationCpu? cpu = null;
        if (a.Get("cpu") is { } c)
        {
            cpu = BifBuilder.CpuNames.TryGetValue(c, out var v) ? v : throw new UsageException($"--cpu {c}: unknown CPU");
        }

        var options = new AddOptions
        {
            Bootloader = a.Has("bootloader"),
            Load = a.GetNumber("load"),
            Startup = a.GetNumber("startup"),
            Offset = a.GetNumber("offset") is { } o ? (long)o : null,
            Device = a.Has("pl") ? DestinationDevice.PL : null,
            Cpu = cpu,
            ExceptionLevel = a.GetNumber("el") is { } el ? el <= 3 ? (int)el : throw new UsageException("--el must be 0..3") : null,
            TrustZone = a.Has("trustzone"),
            Owner = a.Has("uboot") ? PartitionOwner.UBoot : PartitionOwner.Fsbl,
        };
        int? at = null;
        if (a.Get("after") is { } after)
        {
            var group = BootImageEditor.GroupOf(image, Common.Select(image, after));
            at = image.Partitions.IndexOf(group[^1]) + 1;
        }

        var parts = BootImageEditor.AddFile(image, File.ReadAllBytes(file), file, options, at);
        ctx.Out.WriteLine(Common.Inv($"added {parts[0].ImageName}: {parts.Count} partition(s)"));
        return Common.Save(a, image, ctx);
    }
}

internal sealed class RemoveCommand : Command
{
    public override string Name => "remove";
    public override string Summary => "remove an image (all its partitions) or the PMU firmware";
    public override string Arguments => "<BOOT.BIN>";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch, Common.Partition,
        new OptionSpec(new[] { "--pmu" }, null, "remove the PMU firmware (ZynqMP)"),
        Common.Out, Common.InPlace, Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        if (a.Has("pmu"))
        {
            image.PmuFirmware = null;
        }
        else
        {
            var p = Common.Select(image, a.Require("partition", "the partition"));
            BootImageEditor.RemoveImage(image, p);
            ctx.Out.WriteLine("removed " + p.ImageName);
        }

        return Common.Save(a, image, ctx);
    }
}

internal sealed class DtsCommand : Command
{
    public override string Name => "dts";
    public override string Summary => "decompile a device tree of the image to DTS (or save the DTB)";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details => """
        SEL is a partition index or image name; a device tree inside a FIT is "image.ub:fdt-1".
        Without -p the image must hold exactly one device tree.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch, Common.Partition,
        new OptionSpec(new[] { "-o", "--out" }, "FILE", "output file (default: standard output)"),
        new OptionSpec(new[] { "--dtb" }, null, "write the binary DTB instead of DTS"),
        new OptionSpec(new[] { "-l", "--list" }, null, "list the device trees of the image"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        if (a.Has("list"))
        {
            foreach (var t in DeviceTrees.Find(image))
            {
                ctx.Out.WriteLine(Common.Inv($"{image.Partitions.IndexOf(t.Partition),3}  {Common.Describe(t)}"));
            }

            return 0;
        }

        var tree = Common.SingleTree(image, a.Get("partition"));
        var dtb = DeviceTrees.Read(tree);
        if (a.Has("dtb"))
        {
            string target = a.Get("out") ?? throw new UsageException("--dtb needs -o FILE");
            File.WriteAllBytes(target, dtb);
            ctx.Out.WriteLine("written " + target);
            return 0;
        }

        string dts = DeviceTrees.Decompile(dtb);
        if (a.Get("out") is { } file)
        {
            File.WriteAllText(file, dts, new UTF8Encoding(false));
            ctx.Out.WriteLine("written " + file);
        }
        else
        {
            ctx.Out.Write(dts);
        }

        return 0;
    }
}

internal sealed class DtbCommand : Command
{
    public override string Name => "dtb";
    public override string Summary => "put an edited device tree (DTS or DTB) back into the image";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details => """
        A DTS is compiled (dtc syntax, /include/ and #include relative to the DTS); the blob keeps at least
        the old size and gets __symbols__ if the old one had them. In a FIT the hashes are recalculated.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch, Common.Partition,
        new OptionSpec(new[] { "-i", "--input" }, "FILE", "edited .dts or .dtb"),
        Common.Out, Common.InPlace, Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        var tree = Common.SingleTree(image, a.Get("partition"));
        string file = a.Require("input", "the DTS or DTB file");
        var content = File.ReadAllBytes(file);
        byte[] dtb;
        if (ItbEditor.Core.Fdt.FdtBlob.HasMagic(content))
        {
            dtb = content;
        }
        else
        {
            var built = DeviceTrees.Compile(Encoding.UTF8.GetString(content), DeviceTrees.Read(tree), Path.GetDirectoryName(Path.GetFullPath(file)));
            foreach (var d in built.Diagnostics)
            {
                ctx.Err.WriteLine(d.ToString());
            }

            dtb = built.Dtb ?? throw new CliException("the DTS has errors");
        }

        foreach (var remark in DeviceTrees.Write(tree, dtb))
        {
            ctx.Err.WriteLine("warning: " + remark);
        }

        ctx.Out.WriteLine(Common.Inv($"{Common.Describe(tree)}: device tree replaced ({dtb.Length} bytes)"));
        return Common.Save(a, image, ctx);
    }
}

internal sealed class BootargsCommand : Command
{
    public override string Name => "bootargs";
    public override string Summary => "show or change /chosen/bootargs of the device trees in the image";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details => "Without -p every device tree is shown or changed (DTB partitions and DTBs in FIT images).";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch, Common.Partition,
        new OptionSpec(new[] { "-s", "--set" }, "TEXT", "new kernel command line"),
        new OptionSpec(new[] { "--remove" }, null, "remove bootargs"),
        Common.Out, Common.InPlace, Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        var trees = Common.SelectTrees(image, a.Get("partition"));
        string? value = a.Get("set");
        bool remove = a.Has("remove");
        if (value is null && !remove)
        {
            foreach (var t in trees)
            {
                ctx.Out.WriteLine($"{Common.Describe(t)}: {DeviceTrees.GetBootargs(DeviceTrees.Read(t)) ?? "(none)"}");
            }

            return 0;
        }

        // A FIT holding several trees is rewritten once per tree: re-find each location after a change.
        foreach (var name in trees.Select(Common.Describe).ToList())
        {
            var t = DeviceTrees.Find(image).First(x => Common.Describe(x) == name);
            foreach (var remark in DeviceTrees.Write(t, DeviceTrees.SetBootargs(DeviceTrees.Read(t), remove ? null : value)))
            {
                ctx.Err.WriteLine("warning: " + remark);
            }

            ctx.Out.WriteLine($"{name}: {(remove ? "bootargs removed" : "bootargs = " + value)}");
        }

        return Common.Save(a, image, ctx);
    }
}

internal sealed class CompareCommand : Command
{
    public override string Name => "compare";
    public override string Summary => "compare two boot images: header fields, partitions, differing bytes";
    public override string Arguments => "<LEFT.BIN> <RIGHT.BIN>";
    public override string Details =>
        "Partitions are paired by image name. '*' marks changed fields. With -p the partition's differences are\n" +
        "shown in detail: DTS lines for a device tree (also inside FIT), otherwise a hex dump of the differing rows.\n" +
        "Exit code 0; with --exit-code 1 when the images differ (positions of partitions don't count).";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        new OptionSpec(new[] { "--all" }, null, "list unchanged fields too"),
        new OptionSpec(new[] { "-p", "--partition" }, "SEL", "details of one pair: its number in the list (0, 1, ...) or image name"),
        new OptionSpec(new[] { "--hex" }, null, "with -p: hex dump even when a text form exists"),
        new OptionSpec(new[] { "--max-rows" }, "N", "with -p: rows of the hex dump (default 256)"),
        new OptionSpec(new[] { "--exit-code" }, null, "exit with 1 when the images differ"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        if (a.Positional.Count != 2)
        {
            throw new UsageException("expected two boot images");
        }

        var arch = Common.ArchOf(a);
        var left = BootImageReader.Read(File.ReadAllBytes(a.Positional[0]), arch);
        var right = BootImageReader.Read(File.ReadAllBytes(a.Positional[1]), arch);
        var c = BootImageComparer.Compare(left, right);
        if (a.Get("partition") is { } sel)
        {
            var pair = SelectPair(c, sel);
            ctx.Out.Write(PairDetails(pair, left.Image.Arch, right.Image.Arch, a, Path.GetFileName(a.Positional[0]), Path.GetFileName(a.Positional[1])));
        }
        else
        {
            ctx.Out.WriteLine($"--- {a.Positional[0]}");
            ctx.Out.WriteLine($"+++ {a.Positional[1]}");
            ctx.Out.Write(BootImageComparer.Report(c, a.Has("all")));
        }

        return a.Has("exit-code") && !c.IsEquivalent ? 1 : 0;
    }

    private static PartitionComparison SelectPair(ImageComparison c, string selector)
    {
        if (int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            return index < c.Partitions.Count
                ? c.Partitions[index]
                : throw new CliException(Common.Inv($"no pair {index} (the comparison has {c.Partitions.Count})"));
        }

        return c.Partitions.FirstOrDefault(p =>
                   string.Equals(p.Left?.ImageName, selector, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.Right?.ImageName, selector, StringComparison.OrdinalIgnoreCase))
               ?? throw new CliException($"no partition named '{selector}' in either image");
    }

    private static string PairDetails(PartitionComparison p, BootArch leftArch, BootArch rightArch, ParsedArgs a, string leftName, string rightName)
    {
        var sb = new StringBuilder();
        sb.Append(p.Name).Append(": ").Append(BootImageComparer.StatusText(p.Status)).Append('\n');
        foreach (var f in p.Fields)
        {
            sb.Append(f.IsChanged ? " * " : "   ").Append(f.Name.PadRight(24)).Append(' ')
              .Append((f.Left ?? "—").PadRight(34)).Append(' ').Append(f.Right ?? "—").Append('\n');
        }

        if (p.Left is null || p.Right is null || !p.DataDiffers)
        {
            return sb.ToString();
        }

        sb.Append('\n');
        string? lt = a.Has("hex") ? null : BootImageComparer.ContentText(leftArch, p.Left);
        string? rt = lt is null ? null : BootImageComparer.ContentText(rightArch, p.Right);
        if (lt is not null && rt is not null)
        {
            string diff = TextDiff.Unified(lt, rt, 3, leftName, rightName);
            if (diff.Length > 0)
            {
                return sb.Append(diff).ToString();
            }

            sb.Append("same contents in text form; differing bytes:\n");
        }

        int rows = (int)Math.Min(a.GetNumber("max-rows") ?? 256, int.MaxValue);
        return sb.Append(ByteDiff.HexDump(p.Left.Data, p.Right.Data, rows)).ToString();
    }
}

internal sealed class VerifyCommand : Command
{
    public override string Name => "verify";
    public override string Summary => "verify checksums and RSA signatures (Zynq MD5 / RSA-2048, ZynqMP SHA3 / RSA-4096)";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details =>
        "Checks the header checksums, partition checksums, SPK, header, boot header and partition signatures with\n" +
        "the public keys in the certificates, and prints the PPK hash to compare with the eFuses.\n" +
        "Exit code 1 when a check fails (with --require also when the image has no checksums or signatures).";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        new OptionSpec(new[] { "--ppk-hash" }, "HEX", "also require this PPK hash (as in the eFuses)"),
        new OptionSpec(new[] { "--require" }, null, "fail when nothing is signed or checksummed"),
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var bytes = File.ReadAllBytes(Common.Input(a));
        var read = BootImageReader.Read(bytes, Common.ArchOf(a));
        var report = BootImageVerifier.Verify(bytes, read);
        ctx.Out.Write(BootImageVerifier.Report(report));
        bool fail = !report.AllValid || (a.Has("require") && !report.HasSecurity);
        if (a.Get("ppk-hash") is { } expected)
        {
            string want = expected.Replace(" ", "", StringComparison.Ordinal).Replace("0x", "", StringComparison.OrdinalIgnoreCase);
            if (report.PpkHash is null || !string.Equals(report.PpkHash, want, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Out.WriteLine("the PPK hash does not match " + expected);
                fail = true;
            }
            else
            {
                ctx.Out.WriteLine("the PPK hash matches");
            }
        }

        return fail ? 1 : 0;
    }
}

internal sealed class SignCommand : Command
{
    public override string Name => "sign";
    public override string Summary => "sign an image with RSA keys (again), or remove its signatures and checksums";
    public override string Arguments => "<BOOT.BIN>";
    public override string Details =>
        "Signed or checksummed partitions are turned back into plain data first (encrypted ones are kept), then the\n" +
        "image is written with new certificates: the partitions chosen with -p (default: all) are authenticated and\n" +
        "a header certificate is added, as bootgen does. Keys: PEM, 2048-bit for Zynq-7000, 4096-bit for ZynqMP.\n" +
        "With --remove the signatures and checksums are dropped instead.";

    public override IReadOnlyList<OptionSpec> Options { get; } = new[]
    {
        Common.Arch,
        Common.Out,
        Common.InPlace,
        new OptionSpec(new[] { "--psk" }, "PEM", "primary secret key (signs the SPK)"),
        new OptionSpec(new[] { "--ssk" }, "PEM", "secondary secret key (signs headers and partitions)"),
        new OptionSpec(new[] { "-p", "--partitions" }, "LIST", "partitions to authenticate: numbers or image names, comma separated"),
        new OptionSpec(new[] { "--spk-id" }, "N", "ZynqMP: SPK ID (default 0)"),
        new OptionSpec(new[] { "--ppk-select" }, "N", "ZynqMP: PPK eFuse set, 0 or 1"),
        new OptionSpec(new[] { "--spk-select" }, "SEL", "ZynqMP: spk-efuse (default) or user-efuse"),
        new OptionSpec(new[] { "--remove" }, null, "remove signatures and checksums instead of signing"),
        Common.NoCheck,
    };

    public override int Execute(ParsedArgs a, CliContext ctx)
    {
        var image = Common.Load(a).Image;
        if (a.Has("remove"))
        {
            int removed = BootImageEditor.Unprotect(image, keepProtection: false);
            ctx.Out.WriteLine(Common.Inv($"{removed} partition(s) without signatures or checksums now"));
            return Common.Save(a, image, ctx);
        }

        var security = image.Security ?? new SecuritySettings();
        security.PrimaryKey = RsaSigningKey.FromFile(a.Require("psk", "the primary secret key"));
        security.SecondaryKey = RsaSigningKey.FromFile(a.Require("ssk", "the secondary secret key"));
        if (a.GetNumber("spk-id") is { } id)
        {
            security.SpkId = (uint)id;
        }

        if (a.GetNumber("ppk-select") is { } ppk)
        {
            security.PpkSelect = ppk <= 1 ? (uint)ppk : throw new UsageException("--ppk-select is 0 or 1");
        }

        if (a.Get("spk-select") is { } sel)
        {
            security.SpkSelect = sel.ToLowerInvariant() switch
            {
                "spk-efuse" => SpkSelect.SpkEfuse,
                "user-efuse" => SpkSelect.UserEfuse,
                _ => throw new UsageException("--spk-select is spk-efuse or user-efuse"),
            };
        }

        image.Security = security;
        int unwrapped = BootImageEditor.Unprotect(image);
        var targets = a.Get("partitions") is { } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SelectMany(s => BootImageEditor.GroupOf(image, Common.Select(image, s))).Distinct().ToList()
            : image.Partitions.ToList();
        foreach (var p in targets)
        {
            if (p.IsRaw)
            {
                throw new CliException($"'{p.ImageName}' is encrypted and kept as read: it can't be signed again here");
            }

            p.Attributes = PartitionAttributes.Set(p.Attributes, PartitionAttributes.RsaShift, 1, 1);
        }

        ctx.Out.WriteLine(Common.Inv($"{targets.Count} partition(s) to authenticate ({unwrapped} had signatures or checksums)"));
        return Common.Save(a, image, ctx);
    }
}
