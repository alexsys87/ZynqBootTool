using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Tests;

public sealed class ValidatorTests
{
    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    private static BootImage Load(string dir, string file = "expected.bin") =>
        BootImageReader.Read(File.ReadAllBytes(Fixture(dir, file))).Image;

    private static IEnumerable<string> Codes(BootImage image, CheckSeverity severity) =>
        BootImageValidator.Validate(image).Where(i => i.Severity == severity).Select(i => i.Code);

    [Theory]
    [InlineData("zynq")]
    [InlineData("zynq_multi")]
    [InlineData("zynqmp")]
    public void ReferenceImages_HaveNoProblems(string dir)
    {
        var issues = BootImageValidator.Validate(Load(dir));
        Assert.DoesNotContain(issues, i => i.Severity != CheckSeverity.Info);
    }

    [Fact]
    public void ReferenceImages_NameTheBitstreamDevice()
    {
        var info = BootImageValidator.Validate(Load("zynqmp")).Single(i => i.Code == "BitstreamDevice");
        Assert.Contains("XCZU9", info.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Zynq_FsblTooLargeAndOverlap()
    {
        var image = Load("zynq");
        image.Partitions[0].Data = new byte[200 * 1024];
        image.Partitions.Single(p => p.ImageName == "data.bin").LoadAddress = 0x04000100; // inside u-boot.elf
        Assert.Contains("FsblTooLarge", Codes(image, CheckSeverity.Error));
        Assert.Contains("Overlap", Codes(image, CheckSeverity.Warning));
        Assert.Contains("EntryOutside", Codes(image, CheckSeverity.Warning)); // startup 0x02000010 no longer inside
    }

    [Fact]
    public void Bitstream_ForOtherFamily_IsAnError()
    {
        var image = Load("zynq");
        BootImageEditor.AddFile(image, File.ReadAllBytes(Fixture("zynqmp", "zu.bit")), "zu.bit", new AddOptions());
        Assert.Contains("BitstreamFamily", Codes(image, CheckSeverity.Error));
    }

    [Fact]
    public void ZynqMP_BootloaderChecks()
    {
        var image = Load("zynqmp");
        var boot = image.Partitions[0];
        boot.ExecAddress = 0x100;
        image.PmuFirmware = new byte[130 * 1024];
        image.Header.Attributes = 0; // R5 single, but the bootloader is for A53-0
        Assert.Contains("FsblEntry", Codes(image, CheckSeverity.Error));
        Assert.Contains("PmuTooLarge", Codes(image, CheckSeverity.Error));
        Assert.Contains("HeaderCore", Codes(image, CheckSeverity.Warning));

        boot.LoadAddress = 0x10000;
        Assert.Contains("FsblLoadAddress", Codes(image, CheckSeverity.Warning));
    }

    [Fact]
    public void ZynqMP_R5MarkedAArch64()
    {
        var image = Load("zynqmp");
        var app = image.Partitions.First(p => p.ImageName == "app64.elf");
        app.Attributes = PartitionAttributes.Set(app.Attributes, PartitionAttributes.DestCpuShift, 0xF, (uint)DestinationCpu.R5Core0);
        Assert.Contains("R5AArch64", Codes(image, CheckSeverity.Warning));
    }

    [Fact]
    public void DamagedContents_AreReported()
    {
        var image = Load("zynq");
        var fit = image.Partitions.Single(p => p.ImageName == "image.ub");
        fit.Data = (byte[])fit.Data.Clone();
        var kernel = File.ReadAllBytes(Fixture("zynq", "kernel.bin"));
        int at = fit.Data.AsSpan().IndexOf(kernel.AsSpan(0, 64));
        Assert.True(at > 0);
        fit.Data[at + 100] ^= 0xFF; // inside the kernel data: its sha256 hash no longer matches
        var payload = BootImageValidator.Validate(image).Where(i => i.Code == "Payload").ToList();
        Assert.Single(payload);
        Assert.Equal(CheckSeverity.Error, payload[0].Severity);
    }

    [Fact]
    public void NoBootloaderAndEmptyImage()
    {
        var image = Load("zynq");
        image.Partitions.RemoveAt(0);
        Assert.Contains("NoBootloader", Codes(image, CheckSeverity.Warning));
        Assert.Contains("NoPartitions", Codes(BootImage.CreateEmpty(BootArch.ZynqMP), CheckSeverity.Error));
    }

    [Fact]
    public void Messages_AreFormatted()
    {
        foreach (var (code, template) in BootImageValidator.Templates)
        {
            int count = System.Text.RegularExpressions.Regex.Matches(template, @"\{\d+\}").Select(m => m.Value).Distinct().Count();
            var issue = new CheckIssue(CheckSeverity.Info, code, null, Enumerable.Range(0, count).Select(i => "x" + i).ToArray());
            Assert.DoesNotContain("{", issue.Message, StringComparison.Ordinal);
        }
    }
}
