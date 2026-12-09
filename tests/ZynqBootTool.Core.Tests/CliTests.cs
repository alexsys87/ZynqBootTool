using ZynqBootTool.Cli;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Payload;

namespace ZynqBootTool.Core.Tests;

/// <summary>The command line tool, run in-process.</summary>
public sealed class CliTests
{
    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    private static (int Exit, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int exit = ZynqBootTool.Cli.Cli.Run(args, new CliContext { Out = o, Err = e });
        return (exit, o.ToString(), e.ToString());
    }

    [Theory]
    [InlineData("zynq", "zynq", "boot.bif", "expected.bin")]
    [InlineData("zynqmp", "zynqmp", "boot.bif", "expected.bin")]
    [InlineData("zynqmp", "zynqmp", "attrs.bif", "attrs.bin")]
    public void BootgenSyntax_BuildsSameImageAsBootgen(string arch, string dir, string bif, string expected)
    {
        using var tmp = new TempDir();
        string output = Path.Combine(tmp.Path, "BOOT.BIN");
        var r = Run("-arch", arch, "-image", Fixture(dir, bif), "-o", "i", output, "-w", "on");
        Assert.Equal(0, r.Exit);
        Assert.Equal(File.ReadAllBytes(Fixture(dir, expected)), File.ReadAllBytes(output));

        // Like bootgen: no overwrite without -w.
        Assert.Equal(1, Run("-arch", arch, "-image", Fixture(dir, bif), "-o", output).Exit);
    }

    [Theory]
    [InlineData("zynq", "zynq", "system.bit")]
    [InlineData("zynqmp", "zynqmp", "zu.bit")]
    public void ProcessBitstream_MatchesBootgen(string arch, string dir, string bit)
    {
        using var tmp = new TempDir();
        File.Copy(Fixture(dir, bit), Path.Combine(tmp.Path, bit));
        File.WriteAllText(Path.Combine(tmp.Path, "b.bif"), $"all:\n{{\n [destination_device=pl] {bit}\n}}\n");
        Assert.Equal(0, Run("-arch", arch, "-image", Path.Combine(tmp.Path, "b.bif"), "-process_bitstream", "bin").Exit);
        Assert.Equal(File.ReadAllBytes(Fixture(dir, bit + ".bin")), File.ReadAllBytes(Path.Combine(tmp.Path, bit + ".bin")));
    }

    [Fact]
    public void Read_PrintsHeaders()
    {
        var r = Run("-read", Fixture("zynqmp", "expected.bin"));
        Assert.Equal(0, r.Exit);
        Assert.Contains("Architecture: ZynqMP", r.Out, StringComparison.Ordinal);
        Assert.Contains("PARTITION HEADERS", r.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void InfoListAndCheck()
    {
        var info = Run("info", Fixture("zynq", "expected.bin"));
        Assert.Equal(0, info.Exit);
        Assert.Contains("FIT: Test FIT", info.Out, StringComparison.Ordinal);
        Assert.Contains("XC7Z020", info.Out, StringComparison.Ordinal);

        var list = Run("list", Fixture("zynqmp", "expected.bin"));
        Assert.Contains("kernel.uimg", list.Out, StringComparison.Ordinal);
        Assert.Contains("PMU firmware", list.Out, StringComparison.Ordinal);

        Assert.Equal(0, Run("check", Fixture("zynqmp", "expected.bin")).Exit);
        Assert.Equal(0, Run("check", Fixture("zynqmp", "attrs.bin")).Exit);           // warnings only
        Assert.Equal(1, Run("check", "--strict", Fixture("zynqmp", "attrs.bin")).Exit);
        Assert.Equal(0, Run("check", "--arch", "zynq", "--bif", Fixture("zynq", "boot.bif")).Exit);
    }

    [Fact]
    public void Unpack_ThenBuild_ReproducesImage()
    {
        using var tmp = new TempDir();
        string dir = Path.Combine(tmp.Path, "out");
        Assert.Equal(0, Run("unpack", Fixture("zynq", "expected.bin"), "-o", dir).Exit);
        string image = Path.Combine(tmp.Path, "BOOT.BIN");
        Assert.Equal(0, Run("build", Path.Combine(dir, "boot.bif"), "--arch", "zynq", "-o", image).Exit);
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "expected.bin")), File.ReadAllBytes(image));
    }

    [Fact]
    public void RemoveThenAdd_ReproducesImage()
    {
        using var tmp = new TempDir();
        string removed = Path.Combine(tmp.Path, "r.bin");
        string added = Path.Combine(tmp.Path, "a.bin");
        Assert.Equal(0, Run("remove", Fixture("zynqmp", "expected.bin"), "-p", "kernel.uimg", "-o", removed).Exit);
        Assert.Equal(0, Run("add", removed, "-i", Fixture("zynqmp", "kernel.uimg"), "--load", "0x1000000",
            "--cpu", "a53-0", "--el", "2", "--after", "app64.elf", "-o", added).Exit);
        Assert.Equal(File.ReadAllBytes(Fixture("zynqmp", "expected.bin")), File.ReadAllBytes(added));
    }

    [Fact]
    public void ExtractAndReplace()
    {
        using var tmp = new TempDir();
        string bit = Path.Combine(tmp.Path, "x.bit");
        Assert.Equal(0, Run("extract", Fixture("zynq", "expected.bin"), "-p", "system.bit", "-o", bit).Exit);
        string pmu = Path.Combine(tmp.Path, "pmu.elf");
        Assert.Equal(0, Run("extract", Fixture("zynqmp", "expected.bin"), "--pmu", "-o", pmu).Exit);

        // Putting the extracted pieces back gives the same image.
        string a = Path.Combine(tmp.Path, "a.bin");
        string b = Path.Combine(tmp.Path, "b.bin");
        Assert.Equal(0, Run("replace", Fixture("zynq", "expected.bin"), "-p", "1", "-i", bit, "-o", a).Exit);
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "expected.bin")), File.ReadAllBytes(a));
        Assert.Equal(0, Run("replace", Fixture("zynqmp", "expected.bin"), "--pmu", "-i", pmu, "-o", b).Exit);
        Assert.Equal(File.ReadAllBytes(Fixture("zynqmp", "expected.bin")), File.ReadAllBytes(b));
    }

    [Fact]
    public void DeviceTree_DtsDtbAndBootargs()
    {
        using var tmp = new TempDir();
        string image = Fixture("zynq", "expected.bin");
        Assert.Equal(1, Run("dts", image).Exit); // two device trees: -p needed
        var list = Run("dts", image, "--list");
        Assert.Contains("image.ub:fdt-1", list.Out, StringComparison.Ordinal);

        string dts = Path.Combine(tmp.Path, "sys.dts");
        Assert.Equal(0, Run("dts", image, "-p", "system.dtb", "-o", dts).Exit);
        File.WriteAllText(dts, File.ReadAllText(dts).Replace("rw rootwait", "ro quiet", StringComparison.Ordinal));
        string edited = Path.Combine(tmp.Path, "e.bin");
        Assert.Equal(0, Run("dtb", image, "-p", "system.dtb", "-i", dts, "-o", edited).Exit);
        Assert.Contains("ro quiet", Run("bootargs", edited, "-p", "4").Out, StringComparison.Ordinal);

        string set = Path.Combine(tmp.Path, "s.bin");
        Assert.Equal(0, Run("bootargs", image, "--set", "console=ttyPS0 root=/dev/sda1", "-o", set).Exit);
        var back = BootImageReader.Read(File.ReadAllBytes(set)).Image;
        Assert.All(DeviceTrees.Find(back), t => Assert.Equal("console=ttyPS0 root=/dev/sda1", DeviceTrees.GetBootargs(DeviceTrees.Read(t))));
    }

    [Fact]
    public void Usage_ErrorsGiveExitCode2()
    {
        Assert.Equal(2, Run("nosuch").Exit);
        Assert.Equal(2, Run("list").Exit);
        Assert.Equal(2, Run("bootargs", Fixture("zynq", "expected.bin"), "--set", "x").Exit); // no -o / --in-place
        Assert.Equal(2, Run("-arch", "versal", "-image", "x.bif", "-o", "y").Exit);
        Assert.Equal(1, Run("-split", "bin").Exit);
        Assert.Equal(2, Run("-encrypt", "efuse").Exit); // no -image
        Assert.Equal(0, Run("--version").Exit);
        Assert.Equal(0, Run("dtb", "--help").Exit);
    }

    [Fact]
    public void Compare_ReportsDifferencesAndExitCode()
    {
        using var tmp = new TempDir();
        string original = Fixture("zynq", "expected.bin");
        string edited = tmp.File("edited.bin");
        Assert.Equal(0, Run("bootargs", original, "--set", "console=ttyPS0", "-o", edited).Exit);

        Assert.Equal(0, Run("compare", original, original, "--exit-code").Exit);
        var r = Run("compare", original, edited, "--exit-code");
        Assert.Equal(1, r.Exit);
        Assert.Contains("changed  system.dtb", r.Out, StringComparison.Ordinal);
        Assert.Contains("same     fsbl.elf", r.Out, StringComparison.Ordinal);

        var details = Run("compare", original, edited, "-p", "system.dtb");
        Assert.Equal(0, details.Exit);
        Assert.Contains("+\t\tbootargs = \"console=ttyPS0\";", details.Out, StringComparison.Ordinal);
        Assert.Contains("^^", Run("compare", original, edited, "-p", "system.dtb", "--hex").Out, StringComparison.Ordinal);
        Assert.Equal(2, Run("compare", original).Exit);
    }

    [Fact]
    public void Verify_ChecksSignaturesAndPpkHash()
    {
        string signed = Fixture("secure", "zynqmp_auth.bin");
        string ppk = File.ReadAllText(Fixture("secure", "zynqmp_ppk.txt")).Trim();
        var ok = Run("verify", signed, "--ppk-hash", ppk, "--require");
        Assert.Equal(0, ok.Exit);
        Assert.Contains("all checksums and signatures are valid", ok.Out, StringComparison.Ordinal);
        Assert.Contains("the PPK hash matches", ok.Out, StringComparison.Ordinal);
        Assert.Equal(1, Run("verify", signed, "--ppk-hash", "00").Exit);

        Assert.Equal(0, Run("verify", Fixture("zynq", "expected.bin")).Exit);
        Assert.Equal(1, Run("verify", Fixture("zynq", "expected.bin"), "--require").Exit);

        using var tmp = new TempDir();
        var bytes = File.ReadAllBytes(Fixture("secure", "zynq_md5.bin"));
        bytes[BootImageReader.Read(bytes).Image.Partitions[1].SourcePosition] ^= 1;
        File.WriteAllBytes(tmp.File("bad.bin"), bytes);
        var bad = Run("verify", tmp.File("bad.bin"));
        Assert.Equal(1, bad.Exit);
        Assert.Contains("FAIL", bad.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_ResignsAndRemoves()
    {
        using var tmp = new TempDir();
        string signed = Fixture("secure", "zynqmp_auth.bin");
        string psk = Fixture("secure", "keys", "psk4096.pem");
        string ssk = Fixture("secure", "keys", "ssk4096.pem");
        var r = Run("sign", signed, "--psk", psk, "--ssk", ssk, "--spk-id", "1", "-p", "0,1,bl31.elf,4", "-o", tmp.File("again.bin"));
        Assert.Equal(0, r.Exit);
        Assert.Equal(File.ReadAllBytes(signed), File.ReadAllBytes(tmp.File("again.bin")));

        Assert.Equal(0, Run("sign", signed, "--remove", "-o", tmp.File("plain.bin")).Exit);
        Assert.Contains("no checksums or signatures", Run("verify", tmp.File("plain.bin")).Out, StringComparison.Ordinal);
        Assert.Equal(2, Run("sign", signed, "-o", tmp.File("x.bin")).Exit);
    }

    [Fact]
    public void BootgenMode_SecureBifAndEfuseHash()
    {
        using var tmp = new TempDir();
        string output = tmp.File("auth.bin");
        string ppk = tmp.File("ppk.txt");
        var r = Run("-arch", "zynq", "-image", Fixture("secure", "zynq_auth.bif"), "-o", output, "-efuseppkbits", ppk);
        Assert.Equal(0, r.Exit);
        Assert.Equal(File.ReadAllBytes(Fixture("secure", "zynq_auth.bin")), File.ReadAllBytes(output));
        Assert.Equal(File.ReadAllText(Fixture("secure", "zynq_ppk.txt")).Trim(), File.ReadAllText(ppk).Trim());
    }
}
