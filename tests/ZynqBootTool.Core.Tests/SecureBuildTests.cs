using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Secure;

namespace ZynqBootTool.Core.Tests;

/// <summary>Checksums, RSA authentication and AES encryption made by the writer, compared with bootgen byte for byte
/// (Fixtures/secure: test keys and AES key files, references made by make_fixtures.sh).</summary>
public sealed class SecureBuildTests
{
    private static string Secure(string name) => RepoFiles.Get("tests", "ZynqBootTool.Core.Tests", "Fixtures", "secure", name);

    private static byte[] Build(string bif, BootArch arch) => BootImageWriter.Write(BifBuilder.BuildFromFile(Secure(bif), arch)).Bytes;

    [Theory]
    [InlineData("zynq_md5", BootArch.Zynq)]
    [InlineData("zynq_auth", BootArch.Zynq)]
    [InlineData("zynq_enc", BootArch.Zynq)]
    [InlineData("zynqmp_sha3", BootArch.ZynqMP)]
    [InlineData("zynqmp_auth", BootArch.ZynqMP)]
    [InlineData("zynqmp_enc", BootArch.ZynqMP)]
    public void Bif_GivesTheSameBytesAsBootgen(string name, BootArch arch)
    {
        Assert.Equal(File.ReadAllBytes(Secure(name + ".bin")), Build(name + ".bif", arch));
    }

    [Theory]
    [InlineData("zynq_auth.bin", "psk2048.pem", "ssk2048.pem", 0u, 4)]
    [InlineData("zynqmp_auth.bin", "psk4096.pem", "ssk4096.pem", 1u, 5)]
    public void SignedImage_SignedAgainWithTheSameKeys_IsUnchanged(string name, string psk, string ssk, uint spkId, int signed)
    {
        var bytes = File.ReadAllBytes(Secure(name));
        var image = BootImageReader.Read(bytes).Image;
        Assert.Equal(signed, BootImageEditor.Unprotect(image));
        Assert.DoesNotContain(image.Partitions, p => p.IsRaw);
        image.Security = new SecuritySettings
        {
            PrimaryKey = RsaSigningKey.FromFile(Secure("keys/" + psk)),
            SecondaryKey = RsaSigningKey.FromFile(Secure("keys/" + ssk)),
            SpkId = spkId,
        };
        Assert.Equal(bytes, BootImageWriter.Write(image).Bytes);
    }

    [Theory]
    [InlineData("zynq_md5.bin")]
    [InlineData("zynqmp_sha3.bin")]
    public void ChecksummedImage_IsRebuiltWithFreshChecksums(string name)
    {
        var bytes = File.ReadAllBytes(Secure(name));
        var image = BootImageReader.Read(bytes).Image;
        BootImageEditor.Unprotect(image);
        Assert.Equal(bytes, BootImageWriter.Write(image).Bytes);
    }

    [Fact]
    public void Unprotect_CanDropTheProtection()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Secure("zynqmp_auth.bin"))).Image;
        BootImageEditor.Unprotect(image, keepProtection: false);
        var bytes = BootImageWriter.Write(image).Bytes;
        var report = BootImageVerifier.Verify(bytes, BootImageReader.Read(bytes));
        Assert.False(report.HasSecurity);
        Assert.NotNull(image.PmuFirmware);
    }

    [Fact]
    public void EncryptedPartitions_StayAsRead()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Secure("zynqmp_enc.bin"))).Image;
        Assert.Equal(0, BootImageEditor.Unprotect(image));
        Assert.All(image.Partitions, p => Assert.True(p.IsRaw));
    }

    [Theory]
    [InlineData("psk2048.pem", BootArch.Zynq, "zynq_ppk.txt")]
    [InlineData("psk4096.pem", BootArch.ZynqMP, "zynqmp_ppk.txt")]
    public void CertificateKey_GivesBootgensEfuseHash(string key, BootArch arch, string expected)
    {
        var block = RsaSigningKey.FromFile(Secure("keys/" + key)).CertificateKey(arch);
        string hash = arch == BootArch.Zynq
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(block))
            : Convert.ToHexString(Keccak384.Keccak(block));
        Assert.Equal(File.ReadAllText(Secure(expected)).Trim(), hash);
    }

    [Fact]
    public void Keys_MustFitTheArchitecture()
    {
        var key = RsaSigningKey.FromFile(Secure("keys/psk2048.pem"));
        Assert.True(key.IsPrivate);
        Expect.Throws<BootImageException>(() => key.Check(BootArch.ZynqMP, needPrivate: true));
        Expect.Throws<BootImageException>(() => RsaSigningKey.FromPem("not a key"));
    }

    [Fact]
    public void Authentication_NeedsKeysAndASignedBootloader()
    {
        var image = BootImageReader.Read(File.ReadAllBytes(Secure("zynq_auth.bin"))).Image;
        BootImageEditor.Unprotect(image);
        Assert.Contains(BootImageValidator.Validate(image), i => i.Code == "SigningKeysMissing");
        Expect.Throws<BootImageException>(() => BootImageWriter.Write(image));
        Assert.True(BootImageWriter.ComputeLayout(image).Size > 0); // the layout needs no keys

        image.Security = new SecuritySettings
        {
            PrimaryKey = RsaSigningKey.FromFile(Secure("keys/psk2048.pem")),
            SecondaryKey = RsaSigningKey.FromFile(Secure("keys/ssk2048.pem")),
        };
        image.Partitions[0].Attributes = PartitionAttributes.Set(image.Partitions[0].Attributes, PartitionAttributes.RsaShift, 1, 0);
        Assert.Contains(BootImageValidator.Validate(image), i => i.Code == "BootloaderNotSigned");
        Expect.Throws<BootImageException>(() => BootImageWriter.Write(image));
    }

    [Fact]
    public void Encryption_NeedsKeys_AndRefusesChecksumsOnZynqMP()
    {
        var image = BifBuilder.BuildFromFile(Secure("zynqmp_enc.bif"), BootArch.ZynqMP);
        var data = image.Partitions.Last();
        data.Attributes = PartitionAttributes.Set(data.Attributes, PartitionAttributes.ChecksumShift, 7, 3);
        Expect.Throws<BootImageException>(() => BootImageWriter.Write(image));

        data.Attributes = PartitionAttributes.Set(data.Attributes, PartitionAttributes.ChecksumShift, 7, 0);
        data.AesKeys = null;
        Assert.Contains(BootImageValidator.Validate(image), i => i.Code == "AesKeysMissing");
        Expect.Throws<BootImageException>(() => BootImageWriter.Write(image));
    }

    [Fact]
    public void MissingAesKeyFiles_AreCreatedWithSharedKey0()
    {
        string bif = """
            img: {
             [keysrc_encryption] bbram_red_key
             [bootloader, destination_cpu=a53-0, encryption=aes, aeskeyfile=boot.nky] fsbl.elf
             [load=0x100000, destination_cpu=a53-0, encryption=aes, aeskeyfile=data.nky] data.bin
            }
            """;
        var files = new MemoryKeyFiles();
        var fsbl = File.ReadAllBytes(RepoFiles.Get("tests", "ZynqBootTool.Core.Tests", "Fixtures", "zynqmp", "fsbl_a53.elf"));
        var image = BifBuilder.Build(BifDocument.Parse(bif), BootArch.ZynqMP,
            f => f.EndsWith(".nky", StringComparison.Ordinal) ? files.Files[f] : f == "fsbl.elf" ? fsbl : new byte[100], files);
        Assert.Equal(2, files.Files.Count);
        var boot = AesKeyFile.Parse(System.Text.Encoding.ASCII.GetString(files.Files["boot.nky"]));
        var other = AesKeyFile.Parse(System.Text.Encoding.ASCII.GetString(files.Files["data.nky"]));
        Assert.Equal(boot.Keys[0], other.Keys[0]);
        Assert.Equal(boot.Ivs[0], other.Ivs[0]);
        Assert.NotEqual(boot.Keys[1], other.Keys[1]);

        var bytes = BootImageWriter.Write(image).Bytes;
        var read = BootImageReader.Read(bytes);
        Assert.Equal(0x3A5C3C5Au, read.Image.Header.KeySource);
        Assert.Equal(boot.Ivs[0], bytes.AsSpan(0xA0, 12).ToArray());
        Assert.All(read.Image.Partitions, p => Assert.True(PartitionAttributes.IsEncrypted(BootArch.ZynqMP, p.Attributes)));
    }

    [Fact]
    public void AesKeyFile_ReadsAndWritesBootgenFormat()
    {
        var zynq = AesKeyFile.Parse(File.ReadAllText(Secure("aes/zynq.nky")));
        Assert.Equal("xc7z020", zynq.Device);
        Assert.NotNull(zynq.StartCbc);
        Assert.NotNull(zynq.Hmac);
        Assert.Equal(zynq.Keys[0], AesKeyFile.Parse(zynq.ToText()).Keys[0]);

        var mp = AesKeyFile.Parse(File.ReadAllText(Secure("aes/mp_a1.nky")));
        Assert.Equal(2, mp.Keys.Count);
        Assert.Equal(2, mp.Ivs.Count);
        var again = AesKeyFile.Parse(mp.ToText());
        Assert.Equal(mp.Ivs[1], again.Ivs[1]);
        Expect.Throws<BootImageException>(() => AesKeyFile.Parse("Key 0 1234;"));
    }

    private sealed class MemoryKeyFiles : IAesKeyFiles
    {
        public Dictionary<string, byte[]> Files { get; } = new();

        public bool Exists(string name) => Files.ContainsKey(name);

        public void Write(string name, byte[] content) => Files[name] = content;
    }
}
