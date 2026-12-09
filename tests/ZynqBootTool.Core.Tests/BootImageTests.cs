using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Inputs;

namespace ZynqBootTool.Core.Tests;

/// <summary>
/// Checks against reference images made by Xilinx bootgen and zynq-mkbootimage (see Fixtures/make_fixtures.sh).
/// </summary>
public sealed class BootImageTests
{
    private static readonly string[] ZynqNames = { "fsbl.elf", "system.bit", "u-boot.elf", "data.bin", "system.dtb", "image.ub" };
    private static readonly string[] ZynqMPNames = { "fsbl_a53.elf", "zu.bit", "bl31.elf", "app64.elf", "kernel.uimg", "system.dtb" };
    private static readonly string[] EditedNames = { "fsbl.elf", "u-boot.elf", "system.bit", "system.dtb", "image.ub" };

    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    [Theory]
    [InlineData("zynq", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynq_multi", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynqmp", "boot.bif", "expected.bin", BootArch.ZynqMP)]
    [InlineData("zynqmp", "attrs.bif", "attrs.bin", BootArch.ZynqMP)]
    public void BuildFromBif_MatchesBootgenByteForByte(string dir, string bif, string expected, BootArch arch)
    {
        var image = BifBuilder.BuildFromFile(Fixture(dir, bif), arch);
        var result = BootImageWriter.Write(image);

        AssertSameBytes(File.ReadAllBytes(Fixture(dir, expected)), result.Bytes);
    }

    [Theory]
    [InlineData("zynq", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynq_multi", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynqmp", "boot.bif", "expected.bin", BootArch.ZynqMP)]
    [InlineData("zynqmp", "attrs.bif", "attrs.bin", BootArch.ZynqMP)]
    public void ReadThenWrite_ReproducesBootgenImage(string dir, string bif, string expected, BootArch arch)
    {
        _ = bif;
        var original = File.ReadAllBytes(Fixture(dir, expected));
        var read = BootImageReader.Read(original);

        Assert.Equal(arch, read.Image.Arch);
        Assert.Empty(read.Image.Warnings);
        AssertSameBytes(original, BootImageWriter.Write(read.Image).Bytes);
    }

    [Theory]
    [InlineData("zynq", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynq_multi", "boot.bif", "expected.bin", BootArch.Zynq)]
    [InlineData("zynqmp", "boot.bif", "expected.bin", BootArch.ZynqMP)]
    [InlineData("zynqmp", "attrs.bif", "attrs.bin", BootArch.ZynqMP)]
    public void UnpackToBif_ThenBuild_ReproducesImage(string dir, string bif, string expected, BootArch arch)
    {
        _ = bif;
        var original = File.ReadAllBytes(Fixture(dir, expected));
        using var tmp = new TempDir();
        string bifPath = BifUnpacker.UnpackToFolder(BootImageReader.Read(original).Image, tmp.Path, out var warnings);

        Assert.Empty(warnings);
        var rebuilt = BootImageWriter.Write(BifBuilder.BuildFromFile(bifPath, arch)).Bytes;
        AssertSameBytes(original, rebuilt);
    }

    [Fact]
    public void Read_ZynqImage_FindsPartitions()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;

        Assert.Equal(ZynqNames, image.Partitions.Select(p => p.ImageName));
        Assert.True(image.Partitions[0].IsBootloader);
        Assert.Equal(PartitionKind.Bitstream, PartitionContent.Detect(image.Arch, image.Partitions[1]));
        Assert.Equal(0x04000000UL, image.Partitions[2].ExecAddress);
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "data.bin")), image.Partitions[3].Data);
        Assert.Equal(0x02000002UL, image.Partitions[3].LoadAddress);
        Assert.Equal(0x02000010UL, image.Partitions[3].ExecAddress);
        Assert.Equal(PartitionKind.DeviceTree, PartitionContent.Detect(image.Arch, image.Partitions[4]));
        Assert.Equal(0x8000L, image.Partitions[4].Offset);
        Assert.Equal(0x01000000UL, image.Partitions[4].LoadAddress);
        Assert.Equal(PartitionKind.Fit, PartitionContent.Detect(image.Arch, image.Partitions[5]));
        Assert.Equal(File.ReadAllBytes(Fixture("zynq", "system.dtb")), image.Partitions[4].Data);
    }

    [Fact]
    public void Read_ZynqMPImage_SplitsPmuFirmwareAndKeepsSegments()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Fixture("zynqmp", "expected.bin"))).Image;

        Assert.Equal(BootArch.ZynqMP, image.Arch);
        Assert.NotNull(image.PmuFirmware);
        Assert.Equal(ElfFile.Parse(File.ReadAllBytes(Fixture("zynqmp", "pmufw.elf"))).Combine().Data, image.PmuFirmware);
        var images = image.GetImages();
        Assert.Equal(ZynqMPNames, images.Select(i => i.Name));
        Assert.Equal(2, images[2].Partitions.Count);
        Assert.Equal(0x10000010UL, images[3].Partitions[0].ExecAddress);
        Assert.Equal(0xFFFFFFFFUL, images[1].Partitions[0].LoadAddress);
        var bl31 = images[2].Partitions[0];
        Assert.Equal(1u, PartitionAttributes.Get(bl31.Attributes, PartitionAttributes.TrustZoneShift, 1));
        Assert.Equal(DestinationCpu.A53Core0, (DestinationCpu)PartitionAttributes.Get(bl31.Attributes, PartitionAttributes.DestCpuShift, 0xF));
    }

    [Theory]
    [InlineData("zynq", BootArch.Zynq)]
    [InlineData("zynqmp", BootArch.ZynqMP)]
    public void Read_MkbootimageImage_KeepsAllData(string dir, BootArch arch)
    {
        var original = File.ReadAllBytes(Fixture(dir, "mkbootimage.bin"));
        var read = BootImageReader.Read(original);
        Assert.Equal(arch, read.Image.Arch);

        // Rewriting changes the layout to bootgen's, but no partition may lose or change data.
        var rewritten = BootImageReader.Read(BootImageWriter.Write(read.Image).Bytes).Image;
        Assert.Empty(rewritten.Warnings);
        Assert.Equal(read.Image.Partitions.Count, rewritten.Partitions.Count);
        for (int i = 0; i < rewritten.Partitions.Count; i++)
        {
            Assert.Equal(read.Image.Partitions[i].ImageName, rewritten.Partitions[i].ImageName);
            Assert.Equal(read.Image.Partitions[i].Data, rewritten.Partitions[i].Data);
            Assert.Equal(read.Image.Partitions[i].LoadAddress, rewritten.Partitions[i].LoadAddress);
            Assert.Equal(read.Image.Partitions[i].ExecAddress, rewritten.Partitions[i].ExecAddress);
        }
    }

    [Fact]
    public void DetectArch_UsesImageHeaderTable()
    {
        Assert.Equal(BootArch.Zynq, BootImageReader.DetectArch(File.ReadAllBytes(Fixture("zynq", "expected.bin"))));
        Assert.Equal(BootArch.ZynqMP, BootImageReader.DetectArch(File.ReadAllBytes(Fixture("zynqmp", "expected.bin"))));
        Assert.Equal(BootArch.ZynqMP, BootImageReader.DetectArch(File.ReadAllBytes(Fixture("zynqmp", "attrs.bin"))));
    }

    [Fact]
    public void Read_RejectsOtherFiles()
    {
        Expect.Throws<BootImageException>(() => BootImageReader.Read(new byte[4096]));
        Expect.Throws<BootImageException>(() => BootImageReader.Read(File.ReadAllBytes(Fixture("zynq", "fsbl.elf"))));
    }

    [Fact]
    public void Edit_ReplaceRemoveAndMove_ProduceReadableImage()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;
        var dtb = image.Partitions.Single(p => p.ImageName == "system.dtb");
        var newDtb = new byte[] { 0xD0, 0x0D, 0xFE, 0xED, 1, 2, 3, 4, 5 };

        BootImageEditor.ReplaceImage(image, dtb, newDtb, "other.dtb");
        BootImageEditor.RemoveImage(image, image.Partitions.Single(p => p.ImageName == "data.bin"));
        Assert.True(BootImageEditor.MoveImage(image, image.Partitions.Single(p => p.ImageName == "u-boot.elf"), -1));
        Assert.False(BootImageEditor.MoveImage(image, image.Partitions.Single(p => p.ImageName == "u-boot.elf"), -1)); // the bootloader stays first

        var bytes = BootImageWriter.Write(image).Bytes;
        var back = BootImageReader.Read(bytes).Image;
        Assert.Empty(back.Warnings);
        Assert.Equal(EditedNames, back.Partitions.Select(p => p.ImageName));
        Assert.Equal(newDtb, back.Partitions[3].Data);
        Assert.Equal(0x8000L, back.Partitions[3].Offset);
    }

    [Fact]
    public void Edit_AddFiles_SameAsBif()
    {
        var image = BootImage.CreateEmpty(BootArch.Zynq);
        BootImageEditor.AddFile(image, File.ReadAllBytes(Fixture("zynq", "u-boot.elf")), "u-boot.elf", new AddOptions());
        BootImageEditor.AddFile(image, File.ReadAllBytes(Fixture("zynq", "fsbl.elf")), "fsbl.elf", new AddOptions { Bootloader = true });
        BootImageEditor.AddFile(image, File.ReadAllBytes(Fixture("zynq", "system.bit")), "system.bit", new AddOptions(), 1);

        var doc = BifDocument.Parse("img: { [bootloader] fsbl.elf  system.bit  u-boot.elf }");
        var fromBif = BifBuilder.Build(doc, BootArch.Zynq, f => File.ReadAllBytes(Fixture("zynq", f)));
        AssertSameBytes(BootImageWriter.Write(fromBif).Bytes, BootImageWriter.Write(image).Bytes);
    }

    [Fact]
    public void Writer_RejectsOverlappingOffset()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;
        image.Partitions[^1].Offset = 0x1800;
        Expect.Throws<BootImageException>(() => BootImageWriter.Write(image));
    }

    [Fact]
    public void ImageName_EncodedLikeBootgen()
    {
        var eight = BootImageWriter.EncodeName("fsbl.elf");
        Assert.Equal(new byte[] { 0x6C, 0x62, 0x73, 0x66, 0x66, 0x6C, 0x65, 0x2E, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF }, eight.AsSpan(0, 17).ToArray());
        var ten = BootImageWriter.EncodeName("system.bit");
        Assert.Equal(0, ten[12]);
        Assert.Equal(0xFF, ten[16]);
    }

    [Fact]
    public void Bitstream_RoundTripsThroughBitFile()
    {
        var bit = File.ReadAllBytes(Fixture("zynq", "system.bit"));
        var info = BitstreamFile.ParseBit(bit);
        Assert.Equal("7z020clg400", info.Part);

        var zynqData = BitstreamFile.ToPartitionData(bit, BootArch.Zynq);
        Assert.Equal(0, zynqData.Length % 32);
        var back = BitstreamFile.FromPartitionData(zynqData);
        Assert.Equal(info.Payload, back.AsSpan(0, info.Payload.Length).ToArray());

        var zynqmpData = BitstreamFile.ToPartitionData(bit, BootArch.ZynqMP);
        Assert.Equal(info.Payload.Length, zynqmpData.Length);
    }

    [Fact]
    public void Elf_BuiltForPartitions_ParsesBack()
    {
        var blocks = new List<(ulong, byte[])> { (0x1000, new byte[] { 1, 2, 3, 4, 5 }), (0x3000, new byte[] { 9, 9 }) };
        foreach (bool is64 in new[] { false, true })
        {
            var elf = ElfFile.Parse(ElfFile.Build(is64, is64 ? ElfFile.MachineAArch64 : ElfFile.MachineArm, 0x1004, blocks));
            Assert.Equal(is64, elf.Is64);
            Assert.Equal(0x1004UL, elf.Entry);
            Assert.Equal(2, elf.Segments.Count);
            Assert.Equal(0x3000UL, elf.Segments[1].PhysicalAddress);
            var (load, data) = elf.Combine();
            Assert.Equal(0x1000UL, load);
            Assert.Equal(0x2002, data.Length);
        }
    }

    [Fact]
    public void Bif_ParsesCommentsQuotesAndSeparateBrackets()
    {
        var doc = BifDocument.Parse("""
            /* block */ image : {
              // line comment
              [bootloader] [load = 0x10] "dir with space/fsbl.elf"
              [destination_cpu=a53-0,exception_level=el-2]u-boot.elf
            }
            """);
        Assert.Equal("image", doc.Name);
        Assert.Equal(2, doc.Entries.Count);
        Assert.Equal("dir with space/fsbl.elf", doc.Entries[0].File);
        Assert.True(doc.Entries[0].Has("bootloader"));
        Assert.Equal("0x10", doc.Entries[0].Get("load")!.Value);
        Assert.Equal("el-2", doc.Entries[1].Get("exception_level")!.Value);
        Assert.Equal(doc.ToString(), BifDocument.Parse(doc.ToString()).ToString());
    }

    [Fact]
    public void Bif_RejectsUnsupportedSecurityAttributes()
    {
        var doc = BifDocument.Parse("img: { [ppkfile] ppk.pem [bootloader] fsbl.elf }");
        var ex = Expect.Throws<BootImageException>(() => BifBuilder.Build(doc, BootArch.Zynq, _ => Array.Empty<byte>()));
        Assert.Contains("ppkfile", ex.Message, StringComparison.Ordinal);
        doc = BifDocument.Parse("img: { [bootloader, encryption=des] fsbl.elf }");
        ex = Expect.Throws<BootImageException>(() => BifBuilder.Build(doc, BootArch.Zynq, _ => new byte[16]));
        Assert.Contains("encryption=des", ex.Message, StringComparison.Ordinal);
        doc = BifDocument.Parse("img: { [bootloader, checksum=sha3] fsbl.elf }");
        ex = Expect.Throws<BootImageException>(() => BifBuilder.Build(doc, BootArch.Zynq, _ => new byte[16]));
        Assert.Contains("checksum=sha3", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisterInit_ParsesExpressionsAndRoundTrips()
    {
        var regs = RegisterInitFile.Parse("""
            // comment
            .set. 0xF8000008 = 0xDF0D;
            .set. 0xF8000100 = (1 << 4) | 0x3;
            """);
        Assert.Equal(new[] { new RegisterInit(0xF8000008, 0xDF0D), new RegisterInit(0xF8000100, 0x13) }, regs);

        var image = BootImageReader.Read(File.ReadAllBytes(Fixture("zynq", "expected.bin"))).Image;
        image.Header.SetRegisterInit(image.Arch, regs);
        var back = BootImageReader.Read(BootImageWriter.Write(image).Bytes).Image;
        Assert.Equal(regs, back.Header.GetRegisterInit(back.Arch));
        Assert.Equal(regs, RegisterInitFile.Parse(RegisterInitFile.Format(regs)));
    }

    private static void AssertSameBytes(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        int diff = expected.AsSpan().CommonPrefixLength(actual);
        Assert.True(diff == expected.Length, $"First difference at 0x{diff:X}");
    }
}
