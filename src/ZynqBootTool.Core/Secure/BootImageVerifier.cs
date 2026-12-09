using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Secure;

public enum VerifyStatus
{
    Valid,
    Invalid,

    /// <summary>Present but can't be checked (encrypted data without a key, unknown format).</summary>
    NotChecked,
}

/// <summary>One checked item: a checksum or a signature of the headers or of a partition.</summary>
public sealed record VerifyItem(string Target, string What, VerifyStatus Status, string Detail)
{
    /// <summary>Index of the partition the item is about; null for the headers.</summary>
    public int? Partition { get; init; }
}

/// <summary>Everything <see cref="BootImageVerifier.Verify"/> found.</summary>
public sealed record VerifyReport(IReadOnlyList<VerifyItem> Items, string? PpkHash, string PpkHashAlgorithm, IReadOnlyList<uint> SpkIds)
{
    /// <summary>The image has checksums or signatures (header checksums don't count).</summary>
    public bool HasSecurity => Items.Any(i => i.Target != BootImageVerifier.HeadersTarget || i.What != BootImageVerifier.HeaderChecksumWhat);

    public int InvalidCount => Items.Count(i => i.Status == VerifyStatus.Invalid);

    public bool AllValid => InvalidCount == 0;
}

/// <summary>
/// Checks partition checksums (Zynq MD5, ZynqMP SHA3) and RSA authentication (Zynq RSA-2048 with SHA-256,
/// ZynqMP RSA-4096 with SHA3-384 / Keccak-384) of an image as bootgen writes it: SPK signatures,
/// the ZynqMP header and boot header signatures, partition signatures (bitstreams in 8 MB blocks).
/// Signatures are checked with the public keys stored in the certificates; <see cref="VerifyReport.PpkHash"/>
/// is the PPK hash to compare with the eFuses (as <c>bootgen -efuseppkbits</c> prints it).
/// </summary>
public static class BootImageVerifier
{
    internal const string HeadersTarget = "Headers";
    internal const string HeaderChecksumWhat = "Header checksums";

    private const int ZynqCertSize = 0x6C0;
    private const int ZynqBootHeaderSize = 0xA0 + 0x800;
    private const int ZynqKeySize = 256;
    private const int ZynqMPCertSize = 0xEC0;
    private const int ZynqMPKeySize = 512;
    private const int ZynqMPBootHeaderSize = 0xB8 + 0x800;
    private const int PufDataSize = 1544;
    private const int BitstreamChunk = 0x800000;

    private static readonly byte[] Sha256Info = Convert.FromHexString("3031300D060960864801650304020105000420");
    private static readonly byte[] Sha3Info = Convert.FromHexString("3041300D060960864801650304020905000430");
    private static readonly byte[] Sha3InfoEs1 = Convert.FromHexString("3041300D060960864801650304020205000430");

    public static VerifyReport Verify(byte[] file, ReadResult read)
    {
        var items = new List<VerifyItem>();
        var spkIds = new List<uint>();
        byte[]? ppk = null;
        var img = read.Image;
        bool zynq = img.Arch == BootArch.Zynq;

        // Header checksums are plain word sums; listed first.
        var badHeaders = read.PartitionHeaders.Select((p, i) => (p, i)).Where(x => !x.p.ChecksumValid).Select(x => x.i).ToList();
        bool bhOk = img.Header.Checksum == img.Header.ComputeChecksum();
        items.Add(new VerifyItem(HeadersTarget, HeaderChecksumWhat, bhOk && badHeaders.Count == 0 ? VerifyStatus.Valid : VerifyStatus.Invalid,
            !bhOk ? "boot header checksum mismatch"
            : badHeaders.Count > 0 ? "partition header(s) " + string.Join(", ", badHeaders) + ": checksum mismatch"
            : "boot header and partition headers"));

        void Ppk(ReadOnlySpan<byte> cert, int offset, int length, string target)
        {
            var key = cert.Slice(offset, length).ToArray();
            if (ppk is null)
            {
                ppk = key;
            }
            else if (!ppk.AsSpan().SequenceEqual(key))
            {
                items.Add(new VerifyItem(target, "PPK", VerifyStatus.Invalid, "the primary public key differs from the first certificate's"));
            }
        }

        if (read.ImageHeaderTable.Length > 4 && read.ImageHeaderTable[4] is not (0 or 0xFFFFFFFF))
        {
            if (zynq)
            {
                VerifyZynqHeaders(file, read, items, Ppk);
            }
            else
            {
                VerifyZynqMPHeaders(file, read, items, spkIds, Ppk);
            }
        }

        for (int index = 0; index < read.PartitionHeaders.Count; index++)
        {
            int first = items.Count;
            var w = read.PartitionHeaders[index].Words;
            string name = index < img.Partitions.Count ? $"#{index} {img.Partitions[index].ImageName}" : $"#{index}";
            if (zynq)
            {
                VerifyZynqPartition(file, img, w, index, name, items, Ppk);
            }
            else
            {
                VerifyZynqMPPartition(file, img, w, index, name, items, spkIds, Ppk);
            }

            for (int i = first; i < items.Count; i++)
            {
                items[i] = items[i] with { Partition = index };
            }
        }

        string? hash = ppk is null ? null : zynq
            ? Convert.ToHexString(SHA256.HashData(ppk))
            : Convert.ToHexString(Keccak384.Keccak(ppk));
        return new VerifyReport(items, hash, zynq ? "SHA-256" : "SHA3-384 (Keccak)", spkIds.Distinct().ToList());
    }

    // ---------- Zynq-7000 ----------

    private static void VerifyZynqPartition(byte[] file, BootImage img, IReadOnlyList<uint> w, int index, string name, List<VerifyItem> items, PpkSink ppk)
    {
        uint attributes = w[6];
        long data = (long)w[5] * 4;
        long total = (long)w[2] * 4;
        long ac = (long)w[10] * 4;
        uint checksumType = PartitionAttributes.ChecksumType(attributes);

        if (w[0] != w[1])
        {
            items.Add(new VerifyItem(name, "Encryption", VerifyStatus.NotChecked, "AES-CBC encrypted: the contents can't be checked without the key"));
        }

        if (checksumType != 0)
        {
            long end = ac != 0 ? ac + ZynqCertSize : data + total;
            items.Add(checksumType == 1
                ? CheckDigest(file, name, "Checksum (MD5)", data, end, (long)w[8] * 4, MD5.HashData)
                : new VerifyItem(name, "Checksum", VerifyStatus.NotChecked, "unknown checksum type " + checksumType.ToString(CultureInfo.InvariantCulture)));
        }

        if (ac == 0)
        {
            if (PartitionAttributes.IsAuthenticated(attributes))
            {
                items.Add(new VerifyItem(name, "Signature", VerifyStatus.Invalid, "authentication is set but there is no certificate"));
            }

            return;
        }

        if (!Fits(file, ac, ZynqCertSize) || !Fits(file, data, ac + ZynqCertSize - data))
        {
            items.Add(new VerifyItem(name, "Signature", VerifyStatus.Invalid, "the certificate is outside the file"));
            return;
        }

        var cert = file.AsSpan((int)ac, ZynqCertSize);
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(cert);
        ppk(cert, 0x40, 0x240, name);
        var ppkKey = ZynqKey(cert.Slice(0x40, 0x240));
        var spkKey = ZynqKey(cert.Slice(0x280, 0x240));

        // SPK: SHA-256 of the SPK structure (modulus, extension, exponent, padding), signed with the PPK.
        var spkHash = SHA256.HashData(cert.Slice(0x280, 0x240));
        items.Add(Signature(name, "SPK signature", ppkKey, cert.Slice(0x4C0, ZynqKeySize).ToArray(), littleEndian: true, Sha256Info, spkHash,
            $"certificate header 0x{header:X}"));

        // Partition: SHA-256 of the data and the certificate without the partition signature, signed with the SPK.
        // The FSBL signature also covers the boot header with the register init table (checked by the BootROM).
        uint sourceOffset = img.Header[BootHeader.OffSourceOffset];
        bool bootloader = index == 0 && sourceOffset != 0 && data == sourceOffset;
        int length = (int)(ac + ZynqCertSize - ZynqKeySize - data);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (bootloader)
        {
            sha.AppendData(file, 0, ZynqBootHeaderSize);
        }

        sha.AppendData(file, (int)data, length);
        items.Add(Signature(name, "Partition signature", spkKey, cert.Slice(0x5C0, ZynqKeySize).ToArray(), littleEndian: true, Sha256Info, sha.GetHashAndReset(),
            string.Create(CultureInfo.InvariantCulture, $"{length} bytes signed{(bootloader ? " with the boot header" : "")}")));
    }

    private static void VerifyZynqHeaders(byte[] file, ReadResult read, List<VerifyItem> items, PpkSink ppk)
    {
        long ac = (long)read.ImageHeaderTable[4] * 4;
        long start = read.Image.Header[BootHeader.OffImageHeaderTable];
        if (!Fits(file, ac, ZynqCertSize) || start <= 0 || start >= ac)
        {
            items.Add(new VerifyItem(HeadersTarget, "Header signature", VerifyStatus.Invalid, "the header certificate is outside the file"));
            return;
        }

        var cert = file.AsSpan((int)ac, ZynqCertSize);
        ppk(cert, 0x40, 0x240, HeadersTarget);
        var spkHash = SHA256.HashData(cert.Slice(0x280, 0x240));
        items.Add(Signature(HeadersTarget, "SPK signature", ZynqKey(cert.Slice(0x40, 0x240)), cert.Slice(0x4C0, ZynqKeySize).ToArray(), littleEndian: true,
            Sha256Info, spkHash, "certificate header 0x" + BinaryPrimitives.ReadUInt32LittleEndian(cert).ToString("X", CultureInfo.InvariantCulture)));
        int length = (int)(ac + ZynqCertSize - ZynqKeySize - start);
        var hash = SHA256.HashData(file.AsSpan((int)start, length));
        items.Add(Signature(HeadersTarget, "Header signature", ZynqKey(cert.Slice(0x280, 0x240)), cert.Slice(0x5C0, ZynqKeySize).ToArray(), littleEndian: true,
            Sha256Info, hash, string.Create(CultureInfo.InvariantCulture, $"0x{start:X}–0x{start + length:X}")));
    }

    /// <summary>Zynq keys are stored little-endian: modulus, Montgomery extension, exponent.</summary>
    private static RsaKey ZynqKey(ReadOnlySpan<byte> key) => new(
        new BigInteger(key[..ZynqKeySize], isUnsigned: true, isBigEndian: false),
        new BigInteger(key.Slice(2 * ZynqKeySize, 4), isUnsigned: true, isBigEndian: false),
        ZynqKeySize);

    // ---------- ZynqMP ----------

    private static void VerifyZynqMPHeaders(byte[] file, ReadResult read, List<VerifyItem> items, List<uint> spkIds, PpkSink ppk)
    {
        long ac = (long)read.ImageHeaderTable[4] * 4;
        long start = read.Image.Header[BootHeader.OffImageHeaderTable];
        if (!Fits(file, ac, ZynqMPCertSize) || start <= 0 || start >= ac + ZynqMPCertSize)
        {
            items.Add(new VerifyItem(HeadersTarget, "Header signature", VerifyStatus.Invalid, "the header certificate is outside the file"));
            return;
        }

        var cert = file.AsSpan((int)ac, ZynqMPCertSize);
        ppk(cert, 0x40, 0x440, HeadersTarget);
        spkIds.Add(BinaryPrimitives.ReadUInt32LittleEndian(cert[4..]));
        items.Add(SpkSignature(HeadersTarget, cert));

        // Image header table, image and partition headers and the certificate up to the signature; NIST SHA3.
        int length = (int)(ac + ZynqMPCertSize - ZynqMPKeySize - start);
        var hash = Keccak384.Sha3(file.AsSpan((int)start, length));
        items.Add(Signature(HeadersTarget, "Header signature", ZynqMPKey(cert.Slice(0x480, 0x440)), cert.Slice(0xCC0, ZynqMPKeySize).ToArray(),
            littleEndian: false, Sha3Info, hash, string.Create(CultureInfo.InvariantCulture, $"0x{start:X}–0x{start + length:X}"), Sha3InfoEs1));
    }

    private static void VerifyZynqMPPartition(byte[] file, BootImage img, IReadOnlyList<uint> w, int index, string name, List<VerifyItem> items, List<uint> spkIds, PpkSink ppk)
    {
        uint attributes = w[9];
        long data = (long)w[8] * 4;
        long total = (long)w[2] * 4;
        long encrypted = (long)w[0] * 4;
        long unencrypted = (long)w[1] * 4;
        long ac = (long)w[13] * 4;
        uint checksumType = PartitionAttributes.ChecksumType(attributes);
        uint sourceOffset = img.Header[BootHeader.OffSourceOffset];
        bool bootloader = index == 0 && sourceOffset != 0 && data == sourceOffset;
        bool bitstream = PartitionAttributes.GetDestinationDevice(BootArch.ZynqMP, attributes) == DestinationDevice.PL;

        if (checksumType == 3)
        {
            if (bootloader)
            {
                // Appended to the FSBL (after the PMU firmware and FSBL), Keccak like the BootROM.
                items.Add(CheckDigest(file, name, "Checksum (SHA3, Keccak)", data, data + unencrypted, data + unencrypted, d => Keccak384.Keccak(d)));
            }
            else
            {
                long end = ac != 0 ? ac + (CertificateCount(bitstream, encrypted) * (long)ZynqMPCertSize) : data + total;
                items.Add(CheckDigest(file, name, "Checksum (SHA3)", data, end, (long)w[11] * 4, d => Keccak384.Sha3(d)));
            }
        }
        else if (checksumType != 0)
        {
            items.Add(new VerifyItem(name, "Checksum", VerifyStatus.NotChecked, "unknown checksum type " + checksumType.ToString(CultureInfo.InvariantCulture)));
        }

        if (PartitionAttributes.IsEncrypted(BootArch.ZynqMP, attributes))
        {
            items.Add(new VerifyItem(name, "Encryption", VerifyStatus.NotChecked, "AES-GCM encrypted: the contents can't be checked without the key"));
        }

        if (ac == 0)
        {
            if (PartitionAttributes.IsAuthenticated(attributes))
            {
                items.Add(new VerifyItem(name, "Signature", VerifyStatus.Invalid, "authentication is set but there is no certificate"));
            }

            return;
        }

        int certs = CertificateCount(bitstream, encrypted);
        if (!Fits(file, ac, (long)certs * ZynqMPCertSize) || !Fits(file, data, total))
        {
            items.Add(new VerifyItem(name, "Signature", VerifyStatus.Invalid, "the certificate is outside the file"));
            return;
        }

        var cert = file.AsSpan((int)ac, ZynqMPCertSize);
        ppk(cert, 0x40, 0x440, name);
        spkIds.Add(BinaryPrimitives.ReadUInt32LittleEndian(cert[4..]));
        items.Add(SpkSignature(name, cert));
        var spk = ZynqMPKey(cert.Slice(0x480, 0x440));

        if (bootloader)
        {
            // Boot header with the register init table (and PUF helper data), Keccak; checked by the BootROM.
            int bhLength = ZynqMPBootHeaderSize + ((img.Header.Attributes & 0xC0) != 0 ? PufDataSize : 0);
            var bhHash = Keccak384.Keccak(file.AsSpan(0, bhLength));
            items.Add(Signature(name, "Boot header signature", spk, cert.Slice(0xAC0, ZynqMPKeySize).ToArray(), littleEndian: false, Sha3Info, bhHash,
                string.Create(CultureInfo.InvariantCulture, $"0x0–0x{bhLength:X}"), Sha3InfoEs1));
        }

        if (bitstream)
        {
            // Bitstreams: 8 MB blocks, each with its certificate after all the data.
            long dataLength = total - ((long)certs * ZynqMPCertSize);
            var failed = new List<int>();
            for (int i = 0; i < certs; i++)
            {
                long blockStart = data + ((long)i * BitstreamChunk);
                int blockLength = (int)Math.Min(BitstreamChunk, dataLength - ((long)i * BitstreamChunk));
                var blockCert = file.AsSpan((int)(ac + ((long)i * ZynqMPCertSize)), ZynqMPCertSize);
                var buffer = new byte[blockLength + ZynqMPCertSize - ZynqMPKeySize];
                file.AsSpan((int)blockStart, blockLength).CopyTo(buffer);
                blockCert[..(ZynqMPCertSize - ZynqMPKeySize)].CopyTo(buffer.AsSpan(blockLength));
                var item = Signature(name, "Partition signature", spk, blockCert.Slice(0xCC0, ZynqMPKeySize).ToArray(), littleEndian: false, Sha3Info,
                    Keccak384.Sha3(buffer), "", Sha3InfoEs1);
                if (item.Status != VerifyStatus.Valid)
                {
                    failed.Add(i);
                }
            }

            items.Add(new VerifyItem(name, "Partition signature", failed.Count == 0 ? VerifyStatus.Valid : VerifyStatus.Invalid,
                failed.Count == 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{certs} block(s) of up to 8 MB")
                    : "block(s) " + string.Join(", ", failed) + " don't match"));
            return;
        }

        int length = (int)(ac + ZynqMPCertSize - ZynqMPKeySize - data);
        var hash = bootloader ? Keccak384.Keccak(file.AsSpan((int)data, length)) : Keccak384.Sha3(file.AsSpan((int)data, length));
        items.Add(Signature(name, "Partition signature", spk, cert.Slice(0xCC0, ZynqMPKeySize).ToArray(), littleEndian: false, Sha3Info, hash,
            string.Create(CultureInfo.InvariantCulture, $"{length} bytes signed{(bootloader ? ", Keccak" : "")}"), Sha3InfoEs1));
    }

    /// <summary>SPK: hash of the certificate header, SPK ID and SPK, signed with the PPK.</summary>
    private static VerifyItem SpkSignature(string target, ReadOnlySpan<byte> cert)
    {
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(cert);
        var buffer = new byte[8 + 0x440];
        cert[..8].CopyTo(buffer);
        cert.Slice(0x480, 0x440).CopyTo(buffer.AsSpan(8));
        bool nist = (header & 0x80000) != 0;
        var hash = nist ? Keccak384.Sha3(buffer) : Keccak384.Keccak(buffer);
        uint spkId = BinaryPrimitives.ReadUInt32LittleEndian(cert[4..]);
        return Signature(target, "SPK signature", ZynqMPKey(cert.Slice(0x40, 0x440)), cert.Slice(0x8C0, ZynqMPKeySize).ToArray(), littleEndian: false,
            Sha3Info, hash, string.Create(CultureInfo.InvariantCulture, $"SPK ID 0x{spkId:X8}"), Sha3InfoEs1);
    }

    /// <summary>ZynqMP keys are stored big-endian.</summary>
    private static RsaKey ZynqMPKey(ReadOnlySpan<byte> key) => new(
        new BigInteger(key[..ZynqMPKeySize], isUnsigned: true, isBigEndian: true),
        new BigInteger(key.Slice(2 * ZynqMPKeySize, 4), isUnsigned: true, isBigEndian: true),
        ZynqMPKeySize);

    private static int CertificateCount(bool bitstream, long encryptedLength) =>
        bitstream ? (int)Math.Max(1, (encryptedLength + BitstreamChunk - 1) / BitstreamChunk) : 1;

    // ---------- common ----------

    private delegate void PpkSink(ReadOnlySpan<byte> cert, int offset, int length, string target);

    private readonly record struct RsaKey(BigInteger Modulus, BigInteger Exponent, int Size);

    /// <summary>RSA public operation, then a PKCS#1 v1.5 check: 00 01 FF… 00 DigestInfo hash.</summary>
    private static VerifyItem Signature(string target, string what, RsaKey key, byte[] signature, bool littleEndian, byte[] digestInfo, byte[] hash,
        string detail, byte[]? alternativeInfo = null)
    {
        if (key.Modulus.IsZero || key.Exponent.IsZero)
        {
            return new VerifyItem(target, what, VerifyStatus.Invalid, "the certificate has no key");
        }

        var s = new BigInteger(signature, isUnsigned: true, isBigEndian: !littleEndian);
        if (s >= key.Modulus)
        {
            return new VerifyItem(target, what, VerifyStatus.Invalid, "the signature is not below the modulus");
        }

        var m = BigInteger.ModPow(s, key.Exponent, key.Modulus).ToByteArray(isUnsigned: true, isBigEndian: true);
        var em = new byte[key.Size];
        m.CopyTo(em, key.Size - m.Length);
        bool ok = Matches(em, digestInfo, hash) || (alternativeInfo is not null && Matches(em, alternativeInfo, hash));
        if (!ok && em.AsSpan(em.Length - hash.Length).SequenceEqual(hash))
        {
            ok = true; // the hash matches; the padding is not the usual one (bootgen only checks the hash)
            detail = (detail.Length > 0 ? detail + "; " : "") + "non-standard padding";
        }

        return new VerifyItem(target, what, ok ? VerifyStatus.Valid : VerifyStatus.Invalid, ok ? detail : (detail.Length > 0 ? detail + "; " : "") + "hash mismatch");
    }

    private static bool Matches(byte[] em, byte[] digestInfo, byte[] hash)
    {
        int ffs = em.Length - 3 - digestInfo.Length - hash.Length;
        if (em[0] != 0 || em[1] != 1 || em[2 + ffs] != 0)
        {
            return false;
        }

        for (int i = 2; i < 2 + ffs; i++)
        {
            if (em[i] != 0xFF)
            {
                return false;
            }
        }

        return em.AsSpan(3 + ffs, digestInfo.Length).SequenceEqual(digestInfo) && em.AsSpan(em.Length - hash.Length).SequenceEqual(hash);
    }

    private static VerifyItem CheckDigest(byte[] file, string target, string what, long start, long end, long stored, Func<byte[], byte[]> digest)
    {
        if (stored == 0 && !what.Contains("Keccak", StringComparison.Ordinal))
        {
            return new VerifyItem(target, what, VerifyStatus.Invalid, "the checksum offset is zero");
        }

        var probe = digest(Array.Empty<byte>());
        if (start < 0 || end < start || !Fits(file, start, end - start) || !Fits(file, stored, probe.Length))
        {
            return new VerifyItem(target, what, VerifyStatus.Invalid, "outside the file");
        }

        var actual = digest(file.AsSpan((int)start, (int)(end - start)).ToArray());
        var expected = file.AsSpan((int)stored, actual.Length);
        return expected.SequenceEqual(actual)
            ? new VerifyItem(target, what, VerifyStatus.Valid, Convert.ToHexString(actual).ToLowerInvariant())
            : new VerifyItem(target, what, VerifyStatus.Invalid,
                $"stored {Convert.ToHexString(expected).ToLowerInvariant()}, computed {Convert.ToHexString(actual).ToLowerInvariant()}");
    }

    private static bool Fits(byte[] file, long offset, long length) => offset >= 0 && length >= 0 && offset + length <= file.Length;

    /// <summary>Text report (CLI "verify").</summary>
    public static string Report(VerifyReport r)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var i in r.Items)
        {
            string mark = i.Status switch { VerifyStatus.Valid => "ok  ", VerifyStatus.Invalid => "FAIL", _ => "--  " };
            sb.Append(mark).Append("  ").Append(i.Target.PadRight(22)).Append(' ').Append(i.What.PadRight(24)).Append(' ').Append(i.Detail).Append('\n');
        }

        if (r.PpkHash is not null)
        {
            sb.Append('\n').Append("PPK hash (").Append(r.PpkHashAlgorithm).Append(", for the eFuses): ").Append(r.PpkHash).Append('\n');
        }

        if (r.SpkIds.Count > 0)
        {
            sb.Append("SPK ID: ").Append(string.Join(", ", r.SpkIds.Select(id => "0x" + id.ToString("X8", CultureInfo.InvariantCulture)))).Append('\n');
        }

        sb.Append('\n').Append(!r.HasSecurity
            ? "no checksums or signatures in the image"
            : r.AllValid ? "all checksums and signatures are valid" : string.Create(CultureInfo.InvariantCulture, $"{r.InvalidCount} check(s) failed")).Append('\n');
        return sb.ToString();
    }
}
