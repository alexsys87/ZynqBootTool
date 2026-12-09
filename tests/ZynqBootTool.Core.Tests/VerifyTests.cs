using System.Text;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Secure;

namespace ZynqBootTool.Core.Tests;

/// <summary>Checksums and RSA signatures of images made by bootgen (Fixtures/secure, see make_fixtures.sh).</summary>
public sealed class VerifyTests
{
    private static readonly uint[] SpkIdOne = { 1 };

    private static string Fixture(params string[] parts) =>
        RepoFiles.Get(["tests", "ZynqBootTool.Core.Tests", "Fixtures", .. parts]);

    private static VerifyReport Verify(byte[] bytes) => BootImageVerifier.Verify(bytes, BootImageReader.Read(bytes));

    private static VerifyReport Verify(string name) => Verify(File.ReadAllBytes(Fixture("secure", name)));

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    [Fact]
    public void Keccak384_KnownVectors()
    {
        Assert.Equal("ec01498288516fc926459f58e2c6ad8df9b473cb0fc08c2596da7cf0e49be4b298d88cea927ac7f539f1edf228376d25",
            Hex(Keccak384.Sha3("abc"u8)));
        Assert.Equal("0c63a75b845e4f7d01107d852e4c2485c51a50aaaa94fc61995e71bbee983a2ac3713831264adb47fb6bd1e058d5f004",
            Hex(Keccak384.Sha3(ReadOnlySpan<byte>.Empty)));
        Assert.Equal("2c23146a63a29acf99e73b88f8c24eaa7dc60aa771780ccc006afbfa8fe2479b2dd2b21362337441ac12b515911957ff",
            Hex(Keccak384.Keccak(ReadOnlySpan<byte>.Empty)));

        // Several blocks of the 104-byte rate, and an exact multiple of it.
        Assert.Equal("eee9e24d78c1855337983451df97c8ad9eedf256c6334f8e948d252d5e0e76847aa0774ddb90a842190d2c558b4b8340",
            Hex(Keccak384.Sha3(Encoding.ASCII.GetBytes(new string('a', 1_000_000)))));
        Assert.Equal(Hex(Keccak384.Sha3(new byte[208])), Hex(Keccak384.Hash(new byte[208], 0x06)));
    }

    [Theory]
    [InlineData("zynq_md5.bin", 3, 0)]
    [InlineData("zynqmp_sha3.bin", 5, 0)]
    [InlineData("zynq_auth.bin", 1, 8)]
    [InlineData("zynqmp_auth.bin", 0, 13)]
    public void BootgenImages_AreValid(string name, int checksums, int signatures)
    {
        var r = Verify(name);
        Assert.True(r.HasSecurity);
        Assert.True(r.AllValid, BootImageVerifier.Report(r));
        Assert.Equal(checksums, r.Items.Count(i => i.What.StartsWith("Checksum", StringComparison.Ordinal)));
        Assert.Equal(signatures, r.Items.Count(i => i.What.EndsWith("signature", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("zynq_auth.bin", "zynq_ppk.txt")]
    [InlineData("zynqmp_auth.bin", "zynqmp_ppk.txt")]
    public void PpkHash_IsWhatBootgenWritesForTheEfuses(string image, string ppk)
    {
        Assert.Equal(File.ReadAllText(Fixture("secure", ppk)).Trim(), Verify(image).PpkHash);
    }

    [Fact]
    public void ZynqMP_ChecksTheHeaderAndBootHeaderSignatures()
    {
        var r = Verify("zynqmp_auth.bin");
        Assert.Contains(r.Items, i => i.Target == "Headers" && i.What == "Header signature" && i.Status == VerifyStatus.Valid);
        Assert.Contains(r.Items, i => i.Partition == 0 && i.What == "Boot header signature" && i.Status == VerifyStatus.Valid);
        Assert.Contains(r.Items, i => i.Partition == 1 && i.What == "Partition signature" && i.Detail.Contains("block", StringComparison.Ordinal));
        Assert.Equal(SpkIdOne, r.SpkIds);
    }

    [Theory]
    [InlineData("zynq_auth.bin", 1, "Partition signature")]      // system.bit data
    [InlineData("zynq_auth.bin", 0, "Partition signature")]      // boot header (signed with the FSBL)
    [InlineData("zynqmp_auth.bin", 2, "Partition signature")]    // bl31.elf data
    [InlineData("zynqmp_auth.bin", 0, "Boot header signature")]  // boot header
    [InlineData("zynq_md5.bin", 2, "Checksum (MD5)")]
    [InlineData("zynqmp_sha3.bin", 4, "Checksum (SHA3)")]
    [InlineData("zynqmp_sha3.bin", 0, "Checksum (SHA3, Keccak)")]
    public void ChangedByte_IsReported(string name, int partition, string what)
    {
        var bytes = File.ReadAllBytes(Fixture("secure", name));
        var read = BootImageReader.Read(bytes);
        long offset = what == "Boot header signature" || (name == "zynq_auth.bin" && partition == 0)
            ? 0x30C // inside the register init table: no header checksum covers it
            : read.Image.Partitions[partition].SourcePosition + 0x20;
        bytes[offset] ^= 0x40;

        var r = BootImageVerifier.Verify(bytes, BootImageReader.Read(bytes));
        var failed = Assert.Single(r.Items.Where(i => i.Status == VerifyStatus.Invalid));
        Assert.Equal(partition, failed.Partition);
        Assert.Equal(what, failed.What);
    }

    [Fact]
    public void ImageWithoutSecurity_HasOnlyHeaderChecksums()
    {
        var r = Verify(File.ReadAllBytes(Fixture("zynq", "expected.bin")));
        Assert.False(r.HasSecurity);
        Assert.True(r.AllValid);
        Assert.Null(r.PpkHash);
        Assert.Contains("no checksums or signatures", BootImageVerifier.Report(r), StringComparison.Ordinal);
    }

    [Fact]
    public void BrokenHeaderChecksum_IsReported()
    {
        var bytes = File.ReadAllBytes(Fixture("zynq", "expected.bin"));
        bytes[0x48] ^= 1;
        var r = Verify(bytes);
        Assert.False(r.AllValid);
        Assert.Contains(r.Items, i => i.Status == VerifyStatus.Invalid && i.Detail.Contains("boot header", StringComparison.Ordinal));
    }
}
