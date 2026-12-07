using System.Globalization;
using ZynqBootTool.App.Localization;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.App.ViewModels;

/// <summary>One row of the partition table.</summary>
public sealed class PartitionRowViewModel : LocalizedViewModel
{
    public PartitionRowViewModel(BootImage image, BootPartition partition, int index, long? position)
    {
        Image = image;
        Partition = partition;
        Index = index;
        Position = position;
    }

    public BootImage Image { get; }

    public BootPartition Partition { get; }

    public int Index { get; }

    /// <summary>Offset in the image as it will be written; null if the layout is invalid.</summary>
    public long? Position { get; }

    public string Number => Index.ToString(CultureInfo.InvariantCulture);

    /// <summary>Image name; further partitions of a multi-partition image are shown indented.</summary>
    public string Name => Partition.StartsImage || Index == 0 ? Partition.ImageName : "   └ " + Partition.ImageName;

    public PartitionKind Kind => PartitionContent.Detect(Image.Arch, Partition);

    public string KindText
    {
        get
        {
            string key = "Kind_" + Kind;
            string text = Loc.Get(key);
            if (Kind == PartitionKind.UImage && PartitionContent.UImageType(Partition.Data) is { } t)
            {
                text += " (" + t + ")";
            }

            if (Kind == PartitionKind.Bootloader && Image.PmuFirmware is not null)
            {
                text += " + PMU";
            }

            return text;
        }
    }

    public string OffsetText => Position is long p ? Hex(p) + (Partition.Offset is null ? "" : Loc.Get("Image_FixedSuffix")) : "—";

    public string SizeText => Formatting.Size(Partition.Data.Length);

    public string LoadText => Hex(Partition.LoadAddress);

    public string ExecText => Hex(Partition.ExecAddress);

    public string AttributesText => "0x" + Partition.Attributes.ToString("X8", CultureInfo.InvariantCulture);

    public string Summary
    {
        get
        {
            var a = Partition.Attributes;
            var dev = PartitionAttributes.GetDestinationDevice(Image.Arch, a);
            if (Image.Arch == BootArch.Zynq)
            {
                return dev.ToString();
            }

            var cpu = (DestinationCpu)PartitionAttributes.Get(a, PartitionAttributes.DestCpuShift, 0xF);
            string s = dev + (cpu == DestinationCpu.None ? "" : ", " + cpu);
            if (dev == DestinationDevice.PS)
            {
                s += ", EL" + PartitionAttributes.Get(a, PartitionAttributes.ExceptionLevelShift, 3).ToString(CultureInfo.InvariantCulture);
                if (PartitionAttributes.Get(a, PartitionAttributes.TrustZoneShift, 1) != 0)
                {
                    s += ", TZ";
                }
            }

            return s;
        }
    }

    public static string Hex(ulong value) => "0x" + value.ToString(value > uint.MaxValue ? "X16" : "X8", CultureInfo.InvariantCulture);

    public static string Hex(long value) => Hex((ulong)value);
}
