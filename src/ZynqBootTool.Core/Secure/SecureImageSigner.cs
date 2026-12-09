using System.Buffers.Binary;
using System.Security.Cryptography;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Secure;

/// <summary>
/// Fills the authentication certificates, signatures and checksums of an image the writer has laid out, the way
/// bootgen does (the result passes <see cref="BootImageVerifier"/>). Order: certificate keys and SPK signatures,
/// the ZynqMP FSBL checksum, the boot header signature, partition signatures, the header signature, then the
/// checksums of the other partitions (they cover the certificates with their signatures).
/// </summary>
public static class SecureImageSigner
{
    private const int BitstreamChunk = 0x800000;

    internal static readonly byte[] Sha256Info = Convert.FromHexString("3031300D060960864801650304020105000420");
    internal static readonly byte[] Sha3Info = Convert.FromHexString("3041300D060960864801650304020905000430");

    /// <summary>A partition as placed in the output.</summary>
    public sealed record Job(long Position, long DataLength, long TotalLength, long Cert, int CertCount, uint ChecksumKind, bool BootChecksum,
        long ChecksumPosition, bool Bootloader, bool Bitstream);

    public static int CertificateSize(BootArch arch) => arch == BootArch.Zynq ? 0x6C0 : 0xEC0;

    public static int ChecksumSize(uint kind) => kind == 1 ? 16 : 48;

    /// <summary>ZynqMP bitstreams get one certificate per 8 MB block.</summary>
    public static int CertificateCount(BootArch arch, bool bitstream, long length) =>
        arch == BootArch.ZynqMP && bitstream ? (int)Math.Max(1, (length + BitstreamChunk - 1) / BitstreamChunk) : 1;

    public static void Apply(byte[] buf, BootImage image, long headerCert, IReadOnlyList<Job> jobs)
    {
        var arch = image.Arch;
        bool zynq = arch == BootArch.Zynq;
        int certSize = CertificateSize(arch);
        int keySize = RsaSigningKey.KeySize(arch);
        var security = image.Security;
        RsaSigningKey? ppk = null, spk = null;
        byte[]? template = null;
        if (jobs.Any(j => j.CertCount > 0))
        {
            ppk = security?.PrimaryKey ?? throw new BootImageException("Authentication needs the primary secret key (pskfile)");
            spk = security.SecondaryKey ?? throw new BootImageException("Authentication needs the secondary secret key (sskfile)");
            ppk.Check(arch, needPrivate: true);
            spk.Check(arch, needPrivate: true);
            if (security.SpkSelect == SpkSelect.UserEfuse && (security.SpkId == 0 || security.SpkId > 0x100))
            {
                throw new BootImageException("spk_id must be 0x1..0x100 with spk_select=user-efuse");
            }

            template = Template(arch, security, ppk, spk);
        }

        // 1. Certificate bodies (header, keys, SPK signature) everywhere.
        var certs = jobs.Where(j => j.CertCount > 0).SelectMany(j => Enumerable.Range(0, j.CertCount).Select(i => j.Cert + ((long)i * certSize))).ToList();
        if (headerCert >= 0)
        {
            certs.Add(headerCert);
        }

        foreach (long at in certs)
        {
            template!.CopyTo(buf, at);
        }

        // 2. The ZynqMP FSBL checksum follows its data (Keccak, as the BootROM computes it).
        foreach (var j in jobs.Where(j => j.BootChecksum))
        {
            Keccak384.Keccak(buf.AsSpan((int)j.Position, (int)j.DataLength)).CopyTo(buf, j.Position + j.DataLength);
        }

        if (template is not null)
        {
            // 3. ZynqMP: the boot header signature, the same in every certificate.
            if (!zynq)
            {
                uint bhAttributes = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(BootHeader.OffAttributes44));
                int bhLength = 0xB8 + 0x800 + ((bhAttributes & 0xC0) != 0 ? 1544 : 0);
                var bhSignature = spk!.Sign(Keccak384.Keccak(buf.AsSpan(0, bhLength)), Sha3Info, littleEndian: false);
                foreach (long at in certs)
                {
                    bhSignature.CopyTo(buf, at + 0xAC0);
                }
            }

            // 4. Partitions: data (and the padding before the certificate) plus the certificate without the signature.
            int signatureAt = certSize - keySize;
            foreach (var j in jobs.Where(j => j.CertCount > 0))
            {
                if (j.Bitstream && !zynq)
                {
                    long dataLength = j.TotalLength - ((long)j.CertCount * certSize);
                    for (int i = 0; i < j.CertCount; i++)
                    {
                        long blockStart = j.Position + ((long)i * BitstreamChunk);
                        int blockLength = (int)Math.Min(BitstreamChunk, dataLength - ((long)i * BitstreamChunk));
                        long cert = j.Cert + ((long)i * certSize);
                        var block = new byte[blockLength + signatureAt];
                        buf.AsSpan((int)blockStart, blockLength).CopyTo(block);
                        buf.AsSpan((int)cert, signatureAt).CopyTo(block.AsSpan(blockLength));
                        spk!.Sign(Keccak384.Sha3(block), Sha3Info, littleEndian: false).CopyTo(buf, cert + signatureAt);
                    }

                    continue;
                }

                int length = (int)(j.Cert + signatureAt - j.Position);
                byte[] hash;
                if (zynq)
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    if (j.Bootloader)
                    {
                        sha.AppendData(buf, 0, 0xA0 + 0x800); // the Zynq FSBL signature covers the boot header
                    }

                    sha.AppendData(buf, (int)j.Position, length);
                    hash = sha.GetHashAndReset();
                }
                else
                {
                    hash = j.Bootloader ? Keccak384.Keccak(buf.AsSpan((int)j.Position, length)) : Keccak384.Sha3(buf.AsSpan((int)j.Position, length));
                }

                spk!.Sign(hash, zynq ? Sha256Info : Sha3Info, zynq).CopyTo(buf, j.Cert + signatureAt);
            }

            // 5. Headers: image header table to the header certificate without its signature.
            if (headerCert >= 0)
            {
                int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(BootHeader.OffImageHeaderTable));
                int length = (int)(headerCert + signatureAt - start);
                var hash = zynq ? SHA256.HashData(buf.AsSpan(start, length)) : Keccak384.Sha3(buf.AsSpan(start, length));
                spk!.Sign(hash, zynq ? Sha256Info : Sha3Info, zynq).CopyTo(buf, headerCert + signatureAt);
            }
        }

        // 6. Checksums of the other partitions: data and certificates.
        foreach (var j in jobs.Where(j => j.ChecksumKind != 0 && !j.BootChecksum))
        {
            var span = buf.AsSpan((int)j.Position, (int)j.TotalLength);
#pragma warning disable CA5351 // MD5 is what the Zynq-7000 format uses for partition checksums
            byte[] sum = j.ChecksumKind == 1 ? MD5.HashData(span) : Keccak384.Sha3(span);
#pragma warning restore CA5351
            sum.CopyTo(buf, j.ChecksumPosition);
        }
    }

    /// <summary>Certificate up to the signatures: header word, size or SPK ID, UDF, PPK, SPK, SPK signature.</summary>
    private static byte[] Template(BootArch arch, SecuritySettings security, RsaSigningKey ppk, RsaSigningKey spk)
    {
        var cert = new byte[CertificateSize(arch)];
        var ppkBlock = ppk.CertificateKey(arch);
        var spkBlock = spk.CertificateKey(arch);
        if (arch == BootArch.Zynq)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(cert, 0x101);
            BinaryPrimitives.WriteUInt32LittleEndian(cert.AsSpan(4), (uint)cert.Length);
            ppkBlock.CopyTo(cert, 0x40);
            spkBlock.CopyTo(cert, 0x280);
            ppk.Sign(SHA256.HashData(spkBlock), Sha256Info, littleEndian: true).CopyTo(cert, 0x4C0);
        }
        else
        {
            uint header = 0x115 | ((security.PpkSelect & 3) << 16) | ((uint)security.SpkSelect << 18);
            BinaryPrimitives.WriteUInt32LittleEndian(cert, header);
            BinaryPrimitives.WriteUInt32LittleEndian(cert.AsSpan(4), security.SpkId);
            ppkBlock.CopyTo(cert, 0x40);
            spkBlock.CopyTo(cert, 0x480);
            var signed = new byte[8 + spkBlock.Length];
            cert.AsSpan(0, 8).CopyTo(signed);
            spkBlock.CopyTo(signed, 8);
            var hash = (header & 0x80000) != 0 ? Keccak384.Sha3(signed) : Keccak384.Keccak(signed);
            ppk.Sign(hash, Sha3Info, littleEndian: false).CopyTo(cert, 0x8C0);
        }

        return cert;
    }
}
