using System.Globalization;
using System.Security.Cryptography;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Payload;

namespace ZynqBootTool.Core.Compare;

/// <summary>A named value on both sides; null where the side doesn't have it.</summary>
public sealed record FieldDiff(string Name, string? Left, string? Right)
{
    public bool IsChanged => !string.Equals(Left, Right, StringComparison.Ordinal);
}

public enum DiffStatus
{
    /// <summary>Same data and header fields.</summary>
    Same,

    /// <summary>Same data and fields, only the position in the file differs.</summary>
    Moved,

    Changed,

    /// <summary>Only in the right image.</summary>
    Added,

    /// <summary>Only in the left image.</summary>
    Removed,
}

/// <summary>A partition of the left image paired with one of the right image (or with nothing).</summary>
public sealed record PartitionComparison(int? LeftIndex, int? RightIndex, BootPartition? Left, BootPartition? Right, DiffStatus Status, IReadOnlyList<FieldDiff> Fields)
{
    public string Name => Left is not null && Right is not null && Left.ImageName != Right.ImageName
        ? $"{Left.ImageName} → {Right.ImageName}"
        : (Right ?? Left)!.ImageName;

    public bool DataDiffers => Left is null || Right is null || !Left.Data.AsSpan().SequenceEqual(Right.Data);

    public IEnumerable<FieldDiff> ChangedFields => Fields.Where(f => f.IsChanged);
}

/// <summary>Result of <see cref="BootImageComparer.Compare"/>.</summary>
public sealed record ImageComparison(ReadResult Left, ReadResult Right, IReadOnlyList<FieldDiff> Header, IReadOnlyList<PartitionComparison> Partitions)
{
    public bool HeaderChanged => Header.Any(f => f.IsChanged);

    public int ChangedPartitions => Partitions.Count(p => p.Status is not (DiffStatus.Same or DiffStatus.Moved));

    /// <summary>Nothing differs except, possibly, partition positions.</summary>
    public bool IsEquivalent => !HeaderChanged && ChangedPartitions == 0;
}

/// <summary>
/// Compares two boot images: boot header, register init, image header table, PMU firmware and each partition
/// (data, addresses, attributes). Partitions are paired by image name in order (longest common subsequence);
/// unpaired partitions between two pairs are paired by position, as renamed ones.
/// </summary>
public static class BootImageComparer
{
    private const string PositionField = "Position in file";

    public static ImageComparison Compare(ReadResult left, ReadResult right)
    {
        var header = Merge(HeaderFields(left), HeaderFields(right));
        var lp = left.Image.Partitions;
        var rp = right.Image.Partitions;
        var pairs = Pair(lp.Select(p => p.ImageName).ToList(), rp.Select(p => p.ImageName).ToList());
        var partitions = new List<PartitionComparison>();
        foreach (var (li, ri) in pairs)
        {
            var l = li is { } a ? lp[a] : null;
            var r = ri is { } b ? rp[b] : null;
            var fields = Merge(l is null ? [] : PartitionFields(left.Image.Arch, l), r is null ? [] : PartitionFields(right.Image.Arch, r));
            DiffStatus status;
            if (l is null)
            {
                status = DiffStatus.Added;
            }
            else if (r is null)
            {
                status = DiffStatus.Removed;
            }
            else if (fields.Any(f => f.IsChanged && f.Name != PositionField))
            {
                status = DiffStatus.Changed;
            }
            else
            {
                status = fields.Any(f => f.IsChanged) ? DiffStatus.Moved : DiffStatus.Same;
            }

            partitions.Add(new PartitionComparison(li, ri, l, r, status, fields));
        }

        return new ImageComparison(left, right, header, partitions);
    }

    /// <summary>Pairs two name lists: equal names by LCS, the rest of each gap by position.</summary>
    internal static List<(int? Left, int? Right)> Pair(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        int n = left.Count, m = right.Count;
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = left[i] == right[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var result = new List<(int?, int?)>();
        var gapLeft = new List<int>();
        var gapRight = new List<int>();
        void FlushGap()
        {
            int common = Math.Min(gapLeft.Count, gapRight.Count);
            for (int k = 0; k < common; k++)
            {
                result.Add((gapLeft[k], gapRight[k]));
            }

            foreach (int k in gapLeft.Skip(common))
            {
                result.Add((k, null));
            }

            foreach (int k in gapRight.Skip(common))
            {
                result.Add((null, k));
            }

            gapLeft.Clear();
            gapRight.Clear();
        }

        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (left[x] == right[y])
            {
                FlushGap();
                result.Add((x++, y++));
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                gapLeft.Add(x++);
            }
            else
            {
                gapRight.Add(y++);
            }
        }

        while (x < n)
        {
            gapLeft.Add(x++);
        }

        while (y < m)
        {
            gapRight.Add(y++);
        }

        FlushGap();
        return result;
    }

    /// <summary>Both lists by name: the left order first, then names only on the right.</summary>
    private static List<FieldDiff> Merge(IReadOnlyList<(string Name, string Value)> left, IReadOnlyList<(string Name, string Value)> right)
    {
        var rightMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in right)
        {
            rightMap.TryAdd(name, value);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<FieldDiff>();
        foreach (var (name, value) in left)
        {
            if (seen.Add(name))
            {
                list.Add(new FieldDiff(name, value, rightMap.GetValueOrDefault(name)));
            }
        }

        foreach (var (name, value) in right)
        {
            if (seen.Add(name))
            {
                list.Add(new FieldDiff(name, null, value));
            }
        }

        return list;
    }

    private static string Hex(ulong v) => "0x" + v.ToString("X8", CultureInfo.InvariantCulture);

    private static string Size(long bytes) => bytes.ToString("N0", CultureInfo.InvariantCulture) + " B";

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant();

    internal static List<(string Name, string Value)> HeaderFields(ReadResult r)
    {
        var img = r.Image;
        var h = img.Header;
        var list = new List<(string, string)>
        {
            ("Architecture", img.Arch.ToString()),
            ("Width detection", Hex(h[0x20])),
            ("Image identification", Hex(h[0x24])),
            ("Key source", Hex(h[0x28])),
        };
        if (img.Arch == BootArch.Zynq)
        {
            list.Add(("Header version", Hex(h[0x2C])));
            list.Add(("FSBL source offset", Hex(h[0x30])));
            list.Add(("FSBL length", Hex(h[0x34])));
            list.Add(("FSBL load address", Hex(h[0x38])));
            list.Add(("FSBL execution address", Hex(h[0x3C])));
            list.Add(("FSBL total length", Hex(h[0x40])));
            list.Add(("QSPI config word", Hex(h[0x44])));
        }
        else
        {
            list.Add(("FSBL execution address", Hex(h[0x2C])));
            list.Add(("FSBL source offset", Hex(h[0x30])));
            list.Add(("PMU FW length", Hex(h[0x34])));
            list.Add(("PMU FW total length", Hex(h[0x38])));
            list.Add(("FSBL length", Hex(h[0x3C])));
            list.Add(("FSBL total length", Hex(h[0x40])));
            list.Add(("FSBL attributes", Hex(h[0x44])));
        }

        list.Add(("Header checksum", Hex(h.Checksum)));
        list.Add(("Image header table offset", Hex(h[0x98])));
        list.Add(("Partition header offset", Hex(h[0x9C])));
        var regs = h.GetRegisterInit(img.Arch);
        list.Add(("Register init pairs", regs.Count.ToString(CultureInfo.InvariantCulture)));
        foreach (var reg in regs)
        {
            list.Add(($"Register {Hex(reg.Address)}", Hex(reg.Value)));
        }

        if (r.ImageHeaderTable.Length > 4)
        {
            list.Add(("Image header table version", Hex(r.ImageHeaderTable[0])));
            list.Add(("Partition count", r.ImageHeaderTable[1].ToString(CultureInfo.InvariantCulture)));
        }

        if (img.Arch == BootArch.ZynqMP)
        {
            list.Add(("Boot device", img.BootDevice.ToString(CultureInfo.InvariantCulture)));
            list.Add(("PMU firmware", img.PmuFirmware is { } pmu ? $"{Size(pmu.Length)}, sha256 {Digest(pmu)}" : "none"));
        }

        list.Add(("Images", r.ImageHeaders.Count.ToString(CultureInfo.InvariantCulture)));
        return list;
    }

    internal static List<(string Name, string Value)> PartitionFields(BootArch arch, BootPartition p)
    {
        var list = new List<(string, string)>
        {
            ("Image name", p.ImageName),
            ("Content", PartitionContent.Detect(arch, p).ToString()),
            ("Size", Size(p.Data.Length)),
            ("SHA-256", Digest(p.Data)),
            ("Load address", Hex(p.LoadAddress)),
            ("Execution address", Hex(p.ExecAddress)),
            ("Attributes", Hex(p.Attributes)),
        };
        foreach (var (name, value) in PartitionAttributes.Describe(arch, p.Attributes))
        {
            if (arch == BootArch.Zynq && name.EndsWith("alignment", StringComparison.Ordinal))
            {
                continue; // follows from the position, recomputed on every write
            }

            list.Add((name, value));
        }

        if (p.IsRaw)
        {
            list.Add(("Stored as is", "encrypted or authenticated"));
        }

        if (p.SourcePosition >= 0)
        {
            list.Add((PositionField, Hex((ulong)p.SourcePosition)));
        }

        return list;
    }

    /// <summary>
    /// Readable text of a partition for a line diff: DTS for a device tree, FIT/uImage/bitstream description
    /// plus the DTS of each device tree in a FIT. Null when there is no text form.
    /// </summary>
    public static string? ContentText(BootArch arch, BootPartition p)
    {
        if (p.IsRaw)
        {
            return null;
        }

        try
        {
            if (DeviceTrees.IsDtb(p.Data))
            {
                return DeviceTrees.Decompile(p.Data);
            }

            var info = PayloadInspector.Inspect(arch, p);
            if (info is null)
            {
                return null;
            }

            var text = new System.Text.StringBuilder();
            text.Append(info.Title).Append('\n').Append(info.Details.TrimEnd()).Append('\n');
            if (DeviceTrees.IsFit(p.Data))
            {
                var probe = new BootImage(arch, BootHeader.CreateDefault(arch));
                probe.Partitions.Add(p);
                foreach (var location in DeviceTrees.Find(probe))
                {
                    text.Append("\n// ").Append(location.FitImage).Append('\n');
                    text.Append(DeviceTrees.Decompile(DeviceTrees.Read(location)));
                }
            }

            return text.ToString();
        }
        catch (Exception ex) when (ex is ItbEditor.Core.Fdt.FdtException or NotSupportedException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Text report of the comparison (the CLI "compare" output).</summary>
    public static string Report(ImageComparison c, bool all = false)
    {
        var sb = new System.Text.StringBuilder();
        void Line(string s) => sb.Append(s).Append('\n');
        string Mark(FieldDiff f) => f.IsChanged ? "*" : " ";
        string Val(string? v) => v ?? "—";

        Line("BOOT HEADER" + (c.HeaderChanged ? "" : ": same"));
        foreach (var f in c.Header.Where(f => all || f.IsChanged))
        {
            Line($" {Mark(f)} {f.Name,-28} {Val(f.Left),-34} {Val(f.Right)}");
        }

        Line("");
        Line("PARTITIONS");
        foreach (var p in c.Partitions)
        {
            string index = string.Create(CultureInfo.InvariantCulture, $"{(p.LeftIndex is { } l ? l.ToString(CultureInfo.InvariantCulture) : "-")}/{(p.RightIndex is { } r ? r.ToString(CultureInfo.InvariantCulture) : "-")}");
            Line($"  {index,-6} {StatusText(p.Status),-8} {p.Name}");
            if (!all && p.Status is DiffStatus.Same or DiffStatus.Added or DiffStatus.Removed)
            {
                continue;
            }

            foreach (var f in p.Fields.Where(f => all || f.IsChanged))
            {
                Line($"       {Mark(f)} {f.Name,-24} {Val(f.Left),-34} {Val(f.Right)}");
            }

            if (p.Left is { } a && p.Right is { } b && p.DataDiffers)
            {
                var ranges = ByteDiff.Ranges(a.Data, b.Data, mergeGap: 16);
                Line(string.Create(CultureInfo.InvariantCulture,
                    $"         {ByteDiff.Count(a.Data, b.Data):N0} byte(s) differ in {ranges.Count} range(s), first at 0x{ranges[0].Offset:X}"));
            }
        }

        Line("");
        Line(c.IsEquivalent
            ? (c.Partitions.Any(p => p.Status == DiffStatus.Moved) ? "same contents, some partitions are at other offsets" : "no differences in the headers and partitions")
            : string.Create(CultureInfo.InvariantCulture, $"{c.ChangedPartitions} partition(s) differ{(c.HeaderChanged ? ", the boot header differs" : "")}"));
        return sb.ToString();
    }

    public static string StatusText(DiffStatus s) => s switch
    {
        DiffStatus.Same => "same",
        DiffStatus.Moved => "moved",
        DiffStatus.Changed => "changed",
        DiffStatus.Added => "added",
        _ => "removed",
    };
}
