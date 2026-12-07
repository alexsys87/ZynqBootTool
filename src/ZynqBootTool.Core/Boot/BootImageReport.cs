using System.Globalization;
using System.Text;

namespace ZynqBootTool.Core.Boot;

/// <summary>Text dump of the headers of an image, similar to <c>bootgen -read</c>.</summary>
public static class BootImageReport
{
    public static string Describe(ReadResult r)
    {
        var img = r.Image;
        var h = img.Header;
        var sb = new StringBuilder();
        void Line(string s) => sb.Append(s).Append('\n');
        void Field(int off, string name, uint value) =>
            Line(string.Format(CultureInfo.InvariantCulture, "  [0x{0:X3}] {1,-28} 0x{2:X8}", off, name, value));

        Line($"Architecture: {img.Arch}" + (r.ArchDetected ? " (detected)" : ""));
        Line("");
        Line("BOOT HEADER");
        Field(0x00, "Vector 0", h[0]);
        Field(0x20, "Width detection", h[0x20]);
        Field(0x24, "Image identification", h[0x24]);
        Field(0x28, "Key source", h[0x28]);
        if (img.Arch == BootArch.Zynq)
        {
            Field(0x2C, "Header version", h[0x2C]);
            Field(0x30, "FSBL source offset", h[0x30]);
            Field(0x34, "FSBL length", h[0x34]);
            Field(0x38, "FSBL load address", h[0x38]);
            Field(0x3C, "FSBL execution address", h[0x3C]);
            Field(0x40, "FSBL total length", h[0x40]);
            Field(0x44, "QSPI config word", h[0x44]);
        }
        else
        {
            Field(0x2C, "FSBL execution address", h[0x2C]);
            Field(0x30, "FSBL source offset", h[0x30]);
            Field(0x34, "PMU FW length", h[0x34]);
            Field(0x38, "PMU FW total length", h[0x38]);
            Field(0x3C, "FSBL length", h[0x3C]);
            Field(0x40, "FSBL total length", h[0x40]);
            Field(0x44, "FSBL attributes", h[0x44]);
        }

        Field(0x48, "Header checksum", h[0x48]);
        Line(string.Format(CultureInfo.InvariantCulture, "  {0,-35} 0x{1:X8}", "  (computed)", h.ComputeChecksum()));
        Field(0x98, "Image header table offset", h[0x98]);
        Field(0x9C, "Partition header offset", h[0x9C]);
        var regs = h.GetRegisterInit(img.Arch);
        Line($"  Register init pairs: {regs.Count}");
        foreach (var reg in regs)
        {
            Line(string.Format(CultureInfo.InvariantCulture, "      0x{0:X8} = 0x{1:X8}", reg.Address, reg.Value));
        }

        Line("");
        Line("IMAGE HEADER TABLE");
        string[] ihtNames = { "Version", "Partition count", "First partition header (W)", "First image header (W)", "Header auth. cert. (W)", "Boot device" };
        for (int i = 0; i < ihtNames.Length; i++)
        {
            if (i == 5 && img.Arch == BootArch.Zynq)
            {
                break;
            }

            Field(i * 4, ihtNames[i], r.ImageHeaderTable[i]);
        }

        if (img.Arch == BootArch.ZynqMP)
        {
            Field(0x3C, "Checksum", r.ImageHeaderTable[15]);
        }

        Line("");
        Line("IMAGE HEADERS");
        foreach (var ih in r.ImageHeaders)
        {
            Line(string.Format(CultureInfo.InvariantCulture, "  @0x{0:X5}  {1,-24} next(W)=0x{2:X} part.hdr(W)=0x{3:X} partitions={4}",
                ih.HeaderOffset, ih.Name, ih.NextWord, ih.PartitionHeaderWord, ih.PartitionCount));
        }

        Line("");
        Line("PARTITION HEADERS");
        string[] zynq = { "Encrypted length (W)", "Unencrypted length (W)", "Total length (W)", "Load address", "Execution address", "Data offset (W)", "Attributes", "Section count", "Checksum offset (W)", "Image header (W)", "Auth. cert. offset (W)" };
        string[] zynqmp = { "Encrypted length (W)", "Unencrypted length (W)", "Total length (W)", "Next header (W)", "Exec address lo", "Exec address hi", "Load address lo", "Load address hi", "Data offset (W)", "Attributes", "Section count", "Checksum offset (W)", "Image header (W)", "Auth. cert. offset (W)", "Partition number" };
        var names = img.Arch == BootArch.Zynq ? zynq : zynqmp;
        int index = 0;
        foreach (var ph in r.PartitionHeaders)
        {
            string name = index < img.Partitions.Count ? img.Partitions[index].ImageName : "?";
            Line(string.Format(CultureInfo.InvariantCulture, "  #{0} {1} @0x{2:X5}{3}", index, name, ph.HeaderOffset, ph.ChecksumValid ? "" : "  CHECKSUM MISMATCH"));
            for (int i = 0; i < names.Length; i++)
            {
                Field(i * 4, names[i], ph.Words[i]);
            }

            Field(0x3C, "Checksum", ph.Words[15]);
            uint attr = img.Arch == BootArch.Zynq ? ph.Words[6] : ph.Words[9];
            foreach (var (n, v) in PartitionAttributes.Describe(img.Arch, attr))
            {
                Line($"           {n}: {v}");
            }

            index++;
        }

        if (img.Warnings.Count > 0)
        {
            Line("");
            Line("WARNINGS");
            foreach (var w in img.Warnings)
            {
                Line("  " + w);
            }
        }

        return sb.ToString();
    }
}
