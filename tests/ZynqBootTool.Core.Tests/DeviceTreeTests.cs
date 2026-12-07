using ItbEditor.Core.Fit;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Inputs;
using ZynqBootTool.Core.Payload;

namespace ZynqBootTool.Core.Tests;

/// <summary>Device trees, FIT and uImage inside boot images (code shared with ItbEditor); references made by dtc and mkimage.</summary>
public sealed class DeviceTreeTests
{
    private static readonly string[] ZynqTrees = { "system.dtb", "image.ub → fdt-1" };

    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    private static BootImage Load(string dir) => BootImageReader.Read(File.ReadAllBytes(Fixture(dir, "expected.bin"))).Image;

    [Fact]
    public void Find_ListsDtbPartitionsAndFitDeviceTrees()
    {
        var trees = DeviceTrees.Find(Load("zynq"));
        Assert.Equal(ZynqTrees, trees.Select(t => t.DisplayName));
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "system.dtb")), DeviceTrees.Read(trees[0]));
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "system.dtb")), DeviceTrees.Read(trees[1]));
    }

    [Fact]
    public void Compile_SourceGivesSameBlobAsDtc()
    {
        // make_fixtures.sh: dtc -@ -p 256 system.dts
        var original = File.ReadAllBytes(Fixture("zynq", "system.dtb"));
        var result = DeviceTrees.Compile(File.ReadAllText(Fixture("zynq", "system.dts")), original);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(original, result.Dtb);
    }

    [Fact]
    public void DecompileThenCompile_LeavesImageUnchanged()
    {
        var bytes = File.ReadAllBytes(Fixture("zynq", "expected.bin"));
        var image = BootImageReader.Read(bytes).Image;
        foreach (var tree in DeviceTrees.Find(image))
        {
            var dtb = DeviceTrees.Read(tree);
            var rebuilt = DeviceTrees.Compile(DeviceTrees.Decompile(dtb), dtb);
            Assert.True(rebuilt.Success);
            Assert.Equal(dtb, rebuilt.Dtb);
        }

        Assert.Equal(bytes, BootImageWriter.Write(image).Bytes);
    }

    [Fact]
    public void SetBootargs_InDtbAndFit_KeepsFitHashesValid()
    {
        var image = Load("zynq");
        const string args = "console=ttyPS0,115200 root=/dev/sda1 rootwait";
        foreach (var name in DeviceTrees.Find(image).Select(t => t.DisplayName).ToList())
        {
            var tree = DeviceTrees.Find(image).Single(t => t.DisplayName == name);
            Assert.Empty(DeviceTrees.Write(tree, DeviceTrees.SetBootargs(DeviceTrees.Read(tree), args)));
        }

        var back = BootImageReader.Read(BootImageWriter.Write(image).Bytes).Image;
        Assert.All(DeviceTrees.Find(back), t => Assert.Equal(args, DeviceTrees.GetBootargs(DeviceTrees.Read(t))));
        var fit = FitImage.Load(back.Partitions.Single(p => p.ImageName == "image.ub").Data);
        Assert.All(fit.VerifyHashes(), h => Assert.Equal(HashStatus.Ok, h.Status));
        Assert.DoesNotContain(BootImageValidator.Validate(back), i => i.Severity != CheckSeverity.Info);
    }

    [Fact]
    public void Compile_ReportsErrorsWithLine()
    {
        var result = DeviceTrees.Compile("/dts-v1/;\n/ {\n  broken = <1 2;\n};\n");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Severity == ItbEditor.Core.Dts.DtsSeverity.Error && d.Line == 3);
    }

    [Fact]
    public void Inspect_DescribesContents()
    {
        var zynq = Load("zynq");
        var zynqmp = Load("zynqmp");
        Assert.StartsWith("Device tree: Test Zynq board", PayloadInspector.Inspect(zynq.Arch, zynq.Partitions[4])!.Title, StringComparison.Ordinal);
        Assert.StartsWith("FIT: Test FIT", PayloadInspector.Inspect(zynq.Arch, zynq.Partitions[5])!.Title, StringComparison.Ordinal);
        Assert.Equal("Bitstream for XC7Z020", PayloadInspector.Inspect(zynq.Arch, zynq.Partitions[1])!.Title);
        var uimage = zynqmp.Partitions.Single(p => p.ImageName == "kernel.uimg");
        var info = PayloadInspector.Inspect(zynqmp.Arch, uimage)!;
        Assert.StartsWith("uImage: Test kernel", info.Title, StringComparison.Ordinal);
        Assert.Empty(info.Problems);
        Assert.Equal(PartitionKind.UImage, PartitionContent.Detect(zynqmp.Arch, uimage));
    }

    [Fact]
    public void BitstreamDevice_FromIdCode()
    {
        Assert.Equal("XC7Z020", BitstreamDevice.FromIdCode(0x13727093).Name);
        Assert.Equal(BootArch.Zynq, BitstreamDevice.FromIdCode(0x0373C093).Family);
        Assert.Equal("XCZU9", BitstreamDevice.FromIdCode(0x24738093).Name);
        Assert.Equal(BootArch.ZynqMP, BitstreamDevice.FromIdCode(0x04711093).Family);
        Assert.Null(BitstreamDevice.FromIdCode(0x0362D093).Family); // Artix-7
    }
}
