using System.Globalization;
using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Inputs;

namespace ZynqBootTool.Core.Payload;

/// <summary>What is inside a partition, with problems found in it.</summary>
public sealed record PayloadInfo(string Title, string Details, IReadOnlyList<string> Problems);

/// <summary>Describes DTB, FIT, uImage and bitstream partitions (DTB/FIT/uImage code from ItbEditor).</summary>
public static class PayloadInspector
{
    /// <summary>Description of a partition's data, or null for data of no known format.</summary>
    public static PayloadInfo? Inspect(BootArch arch, BootPartition p)
    {
        if (p.IsRaw)
        {
            return null;
        }

        if (PartitionAttributes.GetDestinationDevice(arch, p.Attributes) == DestinationDevice.PL)
        {
            return InspectBitstream(arch, p.Data);
        }

        var data = p.Data;
        try
        {
            if (LegacyUImage.IsLegacy(data))
            {
                return InspectUImage(data);
            }

            if (FdtBlob.HasMagic(data))
            {
                return DeviceTrees.IsFit(data) ? InspectFit(data) : InspectDtb(data);
            }
        }
        catch (Exception ex) when (ex is FdtException or NotSupportedException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return new PayloadInfo("Damaged data", ex.Message, new[] { "Can't be parsed: " + ex.Message });
        }

        return null;
    }

    public static PayloadInfo InspectBitstream(BootArch arch, byte[] data)
    {
        var device = BitstreamDevice.FromPartitionData(data);
        if (device is null)
        {
            return new PayloadInfo("Bitstream", "No IDCODE found in the bitstream.", Array.Empty<string>());
        }

        var problems = new List<string>();
        if (device.Family is { } family && family != arch)
        {
            problems.Add($"The bitstream is for {device.Name}, not for {(arch == BootArch.Zynq ? "Zynq-7000" : "Zynq UltraScale+")}.");
        }

        return new PayloadInfo("Bitstream for " + device.Name, device.ToString(), problems);
    }

    private static PayloadInfo InspectUImage(byte[] data)
    {
        var u = LegacyUImage.Parse(data);
        var problems = new List<string>();
        if (!u.HeaderCrcValid)
        {
            problems.Add("uImage header CRC is wrong.");
        }

        if (!u.DataCrcValid)
        {
            problems.Add(u.Truncated ? "uImage data is truncated." : "uImage data CRC is wrong.");
        }

        return new PayloadInfo($"uImage: {u.Name} ({u.TypeName}, {u.CompressionName})", u.Describe(), problems);
    }

    private static PayloadInfo InspectFit(byte[] data)
    {
        var fit = FitImage.Load(data);
        var problems = new List<string>();
        foreach (var check in fit.VerifyHashes())
        {
            if (check.Status is HashStatus.Mismatch or HashStatus.NoData)
            {
                problems.Add($"FIT image '{check.Image.Name}': {check.Algo} hash {check.Status.ToString().ToLowerInvariant()}.");
            }
        }

        foreach (var broken in fit.FindBrokenReferences())
        {
            problems.Add("FIT: " + broken);
        }

        return new PayloadInfo($"FIT: {fit.Description} ({fit.Images.Count} images)", fit.Describe(), problems);
    }

    private static PayloadInfo InspectDtb(byte[] data)
    {
        var tree = FdtBlob.Read(data);
        var root = tree.Root;
        var sb = new StringBuilder();
        string? model = root.GetString("model");
        var compatible = root.GetProperty("compatible")?.AsStringList() ?? new List<string>();
        sb.Append(CultureInfo.InvariantCulture, $"Model:       {model}\n");
        sb.Append(CultureInfo.InvariantCulture, $"Compatible:  {string.Join(", ", compatible)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"Bootargs:    {tree.FindNode("/chosen")?.GetString("bootargs")}\n");
        sb.Append(CultureInfo.InvariantCulture, $"stdout-path: {tree.FindNode("/chosen")?.GetString("stdout-path")}\n");
        sb.Append(CultureInfo.InvariantCulture, $"Nodes:       {root.DescendantsAndSelf().Count()}\n");
        sb.Append(CultureInfo.InvariantCulture, $"Size:        {FdtBlob.GetTotalSize(data)} bytes, version {tree.Version}\n");
        string title = "Device tree" + (model is null ? "" : ": " + model);
        return new PayloadInfo(title, sb.ToString(), Array.Empty<string>());
    }
}
