using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Compare;
using ZynqBootTool.Core.Payload;

namespace ZynqBootTool.Core.Tests;

/// <summary>Comparison of two boot images: pairing, header and partition fields, byte and text differences.</summary>
public sealed class CompareTests
{
    private static readonly string[] Left = { "fsbl", "a", "b", "c", "d" };
    private static readonly string[] Right = { "fsbl", "b", "x", "d", "e" };

    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    private static ReadResult Read(byte[] data) => BootImageReader.Read(data);

    private static ReadResult Reread(BootImage image) => Read(BootImageWriter.Write(image).Bytes);

    [Theory]
    [InlineData("zynq")]
    [InlineData("zynqmp")]
    public void SameImage_HasNoDifferences(string dir)
    {
        var bytes = File.ReadAllBytes(Fixture(dir, "expected.bin"));
        var c = BootImageComparer.Compare(Read(bytes), Read(bytes));
        Assert.True(c.IsEquivalent);
        Assert.False(c.HeaderChanged);
        Assert.All(c.Partitions, p => Assert.Equal(DiffStatus.Same, p.Status));
        Assert.Contains("no differences", BootImageComparer.Report(c), StringComparison.Ordinal);
    }

    [Fact]
    public void Pairing_ByNameThenByPosition()
    {
        var pairs = BootImageComparer.Pair(Left, Right);

        // fsbl=fsbl, a removed, b=b, c↔x paired as renamed, d=d, e added.
        Assert.Equal(6, pairs.Count);
        Assert.Equal((0, 0), (pairs[0].Left, pairs[0].Right));
        Assert.Equal((1, (int?)null), (pairs[1].Left, pairs[1].Right));
        Assert.Equal((2, 1), (pairs[2].Left, pairs[2].Right));
        Assert.Equal((3, 2), (pairs[3].Left, pairs[3].Right));
        Assert.Equal((4, 3), (pairs[4].Left, pairs[4].Right));
        Assert.Equal(((int?)null, 4), (pairs[5].Left, pairs[5].Right));
    }

    [Fact]
    public void EditedImage_ReportsChangedRemovedAddedAndMoved()
    {
        var original = Read(File.ReadAllBytes(Fixture("zynq", "expected.bin")));
        var edited = Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;
        var uboot = edited.Partitions.First(p => p.ImageName == "u-boot.elf");
        uboot.LoadAddress += 0x1000;
        BootImageEditor.RemoveImage(edited, edited.Partitions.First(p => p.ImageName == "system.bit"));
        edited.Partitions.Add(new BootPartition { ImageName = "extra.bin", Data = new byte[100], LoadAddress = 0x3000000 });

        var c = BootImageComparer.Compare(original, Reread(edited));
        Assert.False(c.IsEquivalent);
        Assert.Equal(DiffStatus.Removed, c.Partitions.Single(p => p.Left?.ImageName == "system.bit").Status);
        Assert.Equal(DiffStatus.Added, c.Partitions.Single(p => p.Right?.ImageName == "extra.bin").Status);

        var ub = c.Partitions.Single(p => p.Left?.ImageName == "u-boot.elf");
        Assert.Equal(DiffStatus.Changed, ub.Status);
        Assert.Contains(ub.ChangedFields, f => f.Name == "Load address" && f.Left == "0x04000000" && f.Right == "0x04001000");
        Assert.False(ub.DataDiffers);

        // The bitstream is gone, so the next partition starts earlier: same data, other position.
        Assert.Equal(DiffStatus.Moved, c.Partitions.Single(p => p.Left?.ImageName == "data.bin").Status);
        // One removed, one added: the count is the same.
        Assert.Contains(c.Header, f => f.Name == "Partition count" && f.Left == "6" && !f.IsChanged);
    }

    [Fact]
    public void ChangedBootargs_ShowInDtsDiff()
    {
        var bytes = File.ReadAllBytes(Fixture("zynq", "expected.bin"));
        var edited = Read(bytes).Image;
        var dtb = DeviceTrees.Find(edited)[0];
        DeviceTrees.Write(dtb, DeviceTrees.SetBootargs(DeviceTrees.Read(dtb), "console=ttyPS0 quiet"));

        var c = BootImageComparer.Compare(Read(bytes), Reread(edited));
        var pair = c.Partitions.Single(p => p.Left?.ImageName == "system.dtb");
        Assert.Equal(DiffStatus.Changed, pair.Status);
        Assert.True(pair.DataDiffers);

        string diff = TextDiff.Unified(
            BootImageComparer.ContentText(BootArch.Zynq, pair.Left!)!,
            BootImageComparer.ContentText(BootArch.Zynq, pair.Right!)!);
        Assert.Contains("+\t\tbootargs = \"console=ttyPS0 quiet\";", diff, StringComparison.Ordinal);
        Assert.Single(diff.Split('\n'), l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal));
    }

    [Fact]
    public void ContentText_OfFitIncludesItsDeviceTree()
    {
        var image = Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;
        string? text = BootImageComparer.ContentText(BootArch.Zynq, image.Partitions.First(p => p.ImageName == "image.ub"));
        Assert.NotNull(text);
        Assert.Contains("// fdt-1", text, StringComparison.Ordinal);
        Assert.Contains("bootargs", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ByteDiff_RangesCountAndDump()
    {
        byte[] a = new byte[40];
        byte[] b = new byte[44];
        b[3] = 1;
        b[4] = 2;
        b[20] = 3;
        Assert.Equal(7, ByteDiff.Count(a, b));
        var ranges = ByteDiff.Ranges(a, b);
        Assert.Equal(new[] { new ByteRange(3, 2), new ByteRange(20, 1), new ByteRange(40, 4) }, ranges);
        Assert.Equal(2, ByteDiff.Ranges(a, b, mergeGap: 16).Count);
        Assert.Equal(0, ByteDiff.Count(a, a));
        Assert.Equal("", ByteDiff.HexDump(a, a));

        string dump = ByteDiff.HexDump(a, b);
        Assert.Contains("-00000000  00 00 00 00", dump, StringComparison.Ordinal);
        Assert.Contains("+00000000  00 00 00 01 02", dump, StringComparison.Ordinal);
        Assert.Contains("           " + "         ^^ ^^", dump, StringComparison.Ordinal);
    }

    [Fact]
    public void TextDiff_ReconstructsBothSides()
    {
        var random = new Random(1234);
        for (int round = 0; round < 200; round++)
        {
            var left = Enumerable.Range(0, random.Next(0, 40)).Select(_ => "l" + random.Next(0, 6)).ToList();
            var right = Enumerable.Range(0, random.Next(0, 40)).Select(_ => "l" + random.Next(0, 6)).ToList();
            var lines = TextDiff.Diff(left, right);
            Assert.Equal(left, lines.Where(l => l.Op != '+').Select(l => l.Text).ToList());
            Assert.Equal(right, lines.Where(l => l.Op != '-').Select(l => l.Text).ToList());

            // Myers gives a shortest script: changes = n + m - 2 * LCS.
            int lcs = Lcs(left, right);
            Assert.Equal(left.Count + right.Count - (2 * lcs), lines.Count(l => l.Op != ' '));
        }
    }

    [Fact]
    public void TextDiff_UnifiedHunks()
    {
        string a = "a\nb\nc\nd\ne\nf\ng\nh\ni\nj\n";
        string b = "a\nb\nC\nd\ne\nf\ng\nh\ni\nj\nk\n";
        string diff = TextDiff.Unified(a, b, 1, "L", "R");
        Assert.Equal("--- L\n+++ R\n@@ -2,3 +2,3 @@\n b\n-c\n+C\n d\n@@ -10,1 +10,2 @@\n j\n+k\n", diff);
        Assert.Equal("", TextDiff.Unified(a, a));
    }

    private static int Lcs(List<string> a, List<string> b)
    {
        var t = new int[a.Count + 1, b.Count + 1];
        for (int i = a.Count - 1; i >= 0; i--)
        {
            for (int j = b.Count - 1; j >= 0; j--)
            {
                t[i, j] = a[i] == b[j] ? t[i + 1, j + 1] + 1 : Math.Max(t[i + 1, j], t[i, j + 1]);
            }
        }

        return t[0, 0];
    }
}
