using System.Buffers.Binary;
using System.Text;

namespace ZynqBootTool.Core.Boot;

/// <summary>Where something ended up in a written image.</summary>
public sealed record LayoutRegion(string Name, long Offset, long Length);

/// <summary>Result of <see cref="BootImageWriter.Write"/>.</summary>
public sealed record WriteResult(byte[] Bytes, IReadOnlyList<LayoutRegion> Layout, IReadOnlyList<string> Warnings);

/// <summary>
/// Serializes a <see cref="BootImage"/> with the same layout bootgen uses: boot header, image header table at 0x8C0,
/// image headers from 0x900 with room for 14 (Zynq) or 32 (ZynqMP) images, partition headers with a null terminator
/// and room for 41/91 headers, then the partitions, each on a 64-byte boundary, gaps filled with 0xFF.
/// </summary>
public static class BootImageWriter
{
    private sealed class Placed
    {
        public required BootPartition Partition { get; init; }
        public required byte[] Bytes { get; init; }
        public required uint Attributes { get; init; }
        public required StoredLengths Lengths { get; init; }
        public long Position { get; set; }
        public int ImageIndex { get; set; }
        public bool FirstInImage { get; set; }
        public int PartitionsInImage { get; set; }

        /// <summary>Offset of the authentication certificate(s) from <see cref="Position"/>; -1 without.</summary>
        public int CertOffset { get; init; } = -1;

        public int CertCount { get; init; }

        /// <summary>Checksum the writer adds: 0 none, 1 MD5, 3 SHA3 (attribute values).</summary>
        public uint ChecksumKind { get; init; }

        /// <summary>The checksum follows the data (ZynqMP FSBL) instead of a section at the end of the image.</summary>
        public bool BootChecksum { get; init; }

        public long ChecksumPosition { get; set; } = -1;

        /// <summary>ZynqMP encrypted FSBL: length of the encrypted PMU firmware at the start of <see cref="Bytes"/>.</summary>
        public int EncryptedPmuLength { get; init; } = -1;

        public bool Encrypted { get; init; }
    }

    private sealed record Plan(
        IReadOnlyList<(string Name, IReadOnlyList<BootPartition> Partitions)> Images,
        List<Placed> Placed,
        long ImageHeaderStart,
        long PartitionHeaderStart,
        long NullHeader,
        long DataStart,
        long Total,
        long HeaderCert);

    /// <summary>Byte offset of every partition (in <see cref="BootImage.Partitions"/> order) and the image size,
    /// without building the image. Throws <see cref="BootImageException"/> for an invalid model.</summary>
    public static (IReadOnlyList<long> Positions, long Size) ComputeLayout(BootImage image)
    {
        var plan = MakePlan(image, sizesOnly: true);
        return (plan.Placed.Select(p => p.Position).ToList(), plan.Total);
    }

    /// <summary>Lays the image out. <paramref name="sizesOnly"/>: encryption is not done and keys are not needed,
    /// only the sizes count (for the editor's layout and checks).</summary>
    private static Plan MakePlan(BootImage image, bool sizesOnly)
    {
        var arch = image.Arch;
        Validate(image);

        var images = image.GetImages();
        int nImages = images.Count;
        int nParts = image.Partitions.Count;

        long ihStart = BootLayout.FirstImageHeaderOffset;
        long phtStart = ihStart + (long)BootLayout.ImageHeaderSize * Math.Max(nImages, BootLayout.ReservedImageHeaders(arch));
        long nullHeader = phtStart + (long)BootLayout.PartitionHeaderSize * nParts;
        long dataStart = phtStart + (long)BootLayout.PartitionHeaderSize * (Math.Max(nParts, BootLayout.ReservedPartitionHeaders(arch)) + 1);

        var placed = new List<Placed>();
        for (int i = 0; i < nImages; i++)
        {
            var parts = images[i].Partitions;
            for (int j = 0; j < parts.Count; j++)
            {
                var pl = Prepare(image, parts[j], placed.Count, sizesOnly);
                pl.ImageIndex = i;
                pl.FirstInImage = j == 0;
                pl.PartitionsInImage = parts.Count;
                placed.Add(pl);
            }
        }

        // Authentication: a certificate for the headers at the end of the header area, before the first partition.
        long headerCert = -1;
        if (placed.Any(p => p.CertCount > 0))
        {
            if (placed.FirstOrDefault(p => p.Partition.IsBootloader) is { } bootPart && bootPart.CertCount == 0 && !bootPart.Partition.IsRaw)
            {
                throw new BootImageException("The bootloader must be authenticated to authenticate the other partitions (as in bootgen)");
            }

            int certSize = Secure.SecureImageSigner.CertificateSize(arch);
            headerCert = dataStart - certSize;
            if (headerCert < nullHeader + BootLayout.PartitionHeaderSize)
            {
                headerCert = BootLayout.Align(nullHeader + BootLayout.PartitionHeaderSize, BootLayout.Alignment);
                dataStart = headerCert + certSize;
            }
        }

        long running = dataStart;
        foreach (var pl in placed)
        {
            long aligned = BootLayout.Align(running, BootLayout.Alignment);
            if (pl.Partition.Offset is long fixedOffset)
            {
                if (fixedOffset < aligned)
                {
                    throw new BootImageException(
                        $"Partition '{pl.Partition.ImageName}' at offset 0x{fixedOffset:X} overlaps the previous data ending at 0x{running:X}");
                }

                if (fixedOffset % 4 != 0)
                {
                    throw new BootImageException($"Offset 0x{fixedOffset:X} of '{pl.Partition.ImageName}' is not word aligned");
                }

                pl.Position = fixedOffset;
            }
            else
            {
                pl.Position = aligned;
            }

            running = pl.Position + pl.Bytes.Length;
        }

        // Checksums of the other partitions: 64-byte aligned sections after all the data.
        foreach (var pl in placed.Where(p => p.ChecksumKind != 0 && !p.BootChecksum))
        {
            pl.ChecksumPosition = BootLayout.Align(running, BootLayout.Alignment);
            running = pl.ChecksumPosition + Secure.SecureImageSigner.ChecksumSize(pl.ChecksumKind);
        }

        long total = placed.Count > 0 ? running : dataStart;
        if (total > int.MaxValue)
        {
            throw new BootImageException("Boot image is larger than 2 GB");
        }

        return new Plan(images, placed, ihStart, phtStart, nullHeader, dataStart, total, headerCert);
    }

    public static WriteResult Write(BootImage image)
    {
        var arch = image.Arch;
        var warnings = new List<string>();
        var plan = MakePlan(image, sizesOnly: false);
        var images = plan.Images;
        var placed = plan.Placed;
        int nImages = images.Count;
        int nParts = placed.Count;
        long ihStart = plan.ImageHeaderStart;
        long phtStart = plan.PartitionHeaderStart;
        long nullHeader = plan.NullHeader;
        long dataStart = plan.DataStart;
        long total = plan.Total;

        var buf = new byte[total];
        buf.AsSpan().Fill(0xFF);
        var layout = new List<LayoutRegion>
        {
            new("Boot header", 0, BootLayout.HeaderSize),
            new("Image header table", BootLayout.ImageHeaderTableOffset, 64),
            new("Image headers", ihStart, phtStart - ihStart),
            new("Partition headers", phtStart, dataStart - phtStart),
        };

        // Boot header.
        var h = image.Header.Clone();
        var boot = placed.FirstOrDefault(p => p.Partition.IsBootloader);
        if (boot is not null)
        {
            var bp = boot.Partition;
            h[BootHeader.OffSourceOffset] = (uint)boot.Position;
            var rl = bp.IsRaw ? image.RawBootLengths : null;
            if (arch == BootArch.Zynq)
            {
                uint len = (uint)(bp.IsRaw ? boot.Bytes.Length : bp.Data.Length);
                h[BootHeader.OffLength34] = rl?.Word34 ?? len;
                h[BootHeader.OffWord38] = (uint)bp.LoadAddress;
                h[BootHeader.OffWord3C] = (uint)bp.ExecAddress;
                h[BootHeader.OffTotalLength40] = rl?.Word40 ?? (boot.Encrypted ? boot.Lengths.EncryptedWords * 4 : len);
            }
            else
            {
                uint pmu = (uint)(image.PmuFirmware?.Length ?? 0);
                uint fsbl = (uint)(bp.IsRaw ? boot.Bytes.Length : bp.Data.Length);
                uint pmuTotal = boot.EncryptedPmuLength >= 0 ? (uint)boot.EncryptedPmuLength : pmu;
                uint fsblTotal = boot.CertCount > 0 || boot.BootChecksum || boot.Encrypted
                    ? (uint)(boot.Bytes.Length - (boot.EncryptedPmuLength >= 0 ? boot.EncryptedPmuLength : BootLayout.Align(pmu, 4)))
                    : fsbl;
                h[BootHeader.OffWord2C] = (uint)bp.ExecAddress;
                h[BootHeader.OffLength34] = rl?.Word34 ?? pmu;
                h[BootHeader.OffWord38] = rl?.Word38 ?? pmuTotal;
                h[BootHeader.OffWord3C] = rl?.Word3C ?? fsbl;
                h[BootHeader.OffTotalLength40] = rl?.Word40 ?? fsblTotal;
                if (!bp.IsRaw)
                {
                    // Boot image hash bits [9:8]: the FSBL checksum type (SHA3 = 3), as bootgen sets them.
                    h.Attributes = (h.Attributes & ~0x300u) | (boot.BootChecksum ? boot.ChecksumKind << 8 : 0);
                }
            }
        }
        else
        {
            for (int o = BootHeader.OffSourceOffset; o <= BootHeader.OffTotalLength40; o += 4)
            {
                if (arch == BootArch.Zynq || o != BootHeader.OffWord2C)
                {
                    h[o] = 0;
                }
            }
        }

        if (placed.Any(p => p.Encrypted))
        {
            // Key source, and on ZynqMP the IV of the FSBL's secure header (IV 0, shared by all key files).
            h.KeySource = Secure.AesKeyFile.KeySourceWord(image.Security!.KeySource);
            if (arch == BootArch.ZynqMP && placed.First(p => p.Encrypted).Partition.AesKeys is { } k)
            {
                var raw = h.ToArray();
                k.Ivs[0].CopyTo(raw, 0xA0);
                h = new BootHeader(raw);
            }
        }

        h[BootHeader.OffImageHeaderTable] = BootLayout.ImageHeaderTableOffset;
        h[BootHeader.OffPartitionHeaderTable] = (uint)phtStart;
        h.UpdateChecksum();
        h.ToArray().CopyTo(buf, 0);

        // Image header table.
        var iht = new uint[16];
        iht[0] = BootLayout.TableVersion;
        iht[1] = (uint)nParts;
        iht[2] = (uint)(phtStart / 4);
        iht[3] = nImages > 0 ? (uint)(ihStart / 4) : 0;
        iht[4] = plan.HeaderCert >= 0 ? (uint)(plan.HeaderCert / 4) : 0;
        if (arch == BootArch.Zynq)
        {
            for (int i = 5; i < 16; i++)
            {
                iht[i] = 0xFFFFFFFF;
            }
        }
        else
        {
            iht[5] = image.BootDevice;
            iht[15] = Checksum(iht.AsSpan(0, 15));
        }

        WriteWords(buf, BootLayout.ImageHeaderTableOffset, iht);

        // Image headers.
        int firstPart = 0;
        for (int i = 0; i < nImages; i++)
        {
            long at = ihStart + (long)i * BootLayout.ImageHeaderSize;
            var words = new uint[4];
            words[0] = i + 1 < nImages ? (uint)((at + BootLayout.ImageHeaderSize) / 4) : 0;
            words[1] = (uint)((phtStart + (long)firstPart * BootLayout.PartitionHeaderSize) / 4);
            words[2] = 0;
            words[3] = (uint)images[i].Partitions.Count;
            WriteWords(buf, at, words);
            EncodeName(images[i].Name, warnings).CopyTo(buf, at + 16);
            firstPart += images[i].Partitions.Count;
        }

        // Partition headers.
        for (int j = 0; j < placed.Count; j++)
        {
            var pl = placed[j];
            var p = pl.Partition;
            long at = phtStart + (long)j * BootLayout.PartitionHeaderSize;
            uint ihWord = (uint)((ihStart + (long)pl.ImageIndex * BootLayout.ImageHeaderSize) / 4);
            uint dataWord = (uint)(pl.Position / 4);
            uint sectionCount = pl.FirstInImage ? (uint)pl.PartitionsInImage : 0;
            uint checksumOff = p.IsRaw
                ? Relocate(p, p.ChecksumOffset, pl.Position, warnings, "checksum")
                : pl.ChecksumPosition >= 0 ? (uint)(pl.ChecksumPosition / 4) : 0;
            uint acOff = p.IsRaw
                ? Relocate(p, p.AuthCertOffset, pl.Position, warnings, "authentication certificate")
                : pl.CertOffset >= 0 ? (uint)((pl.Position + pl.CertOffset) / 4) : 0;
            var w = new uint[16];
            w[0] = pl.Lengths.EncryptedWords;
            w[1] = pl.Lengths.UnencryptedWords;
            w[2] = pl.Lengths.TotalWords;
            if (arch == BootArch.Zynq)
            {
                w[3] = (uint)p.LoadAddress;
                w[4] = (uint)p.ExecAddress;
                w[5] = dataWord;
                w[6] = pl.Attributes;
                w[7] = sectionCount;
                w[8] = checksumOff;
                w[9] = ihWord;
                w[10] = acOff;
            }
            else
            {
                w[3] = j + 1 < placed.Count ? (uint)((at + BootLayout.PartitionHeaderSize) / 4) : 0;
                w[4] = (uint)p.ExecAddress;
                w[5] = (uint)(p.ExecAddress >> 32);
                w[6] = (uint)p.LoadAddress;
                w[7] = (uint)(p.LoadAddress >> 32);
                w[8] = dataWord;
                w[9] = pl.Attributes;
                w[10] = sectionCount;
                w[11] = checksumOff;
                w[12] = ihWord;
                w[13] = acOff;
                w[14] = (uint)j;
            }

            w[15] = Checksum(w.AsSpan(0, 15));
            WriteWords(buf, at, w);
        }

        var nullWords = new uint[16];
        nullWords[15] = 0xFFFFFFFF;
        WriteWords(buf, nullHeader, nullWords);

        // Partition data.
        foreach (var pl in placed)
        {
            pl.Bytes.CopyTo(buf, pl.Position);
            layout.Add(new LayoutRegion(pl.Partition.ImageName, pl.Position, pl.Bytes.Length));
        }

        if (placed.Any(p => p.CertCount > 0 || p.ChecksumKind != 0))
        {
            Secure.SecureImageSigner.Apply(buf, image, plan.HeaderCert, placed.Select(p => new Secure.SecureImageSigner.Job(
                p.Position, p.Lengths.EncryptedWords * 4L, p.Lengths.TotalWords * 4L, p.CertOffset >= 0 ? p.Position + p.CertOffset : -1, p.CertCount,
                p.ChecksumKind, p.BootChecksum, p.ChecksumPosition, p.Partition.IsBootloader,
                PartitionAttributes.GetDestinationDevice(arch, p.Attributes) == DestinationDevice.PL)).ToList());
        }

        if (image.UsesSecurity)
        {
            warnings.Add("The image keeps encrypted or signed partitions as they were read; the rebuilt image may not boot.");
        }

        return new WriteResult(buf, layout, warnings);
    }

    /// <summary>Checks the model before writing.</summary>
    public static void Validate(BootImage image)
    {
        var boots = image.Partitions.Where(p => p.IsBootloader).ToList();
        if (boots.Count > 1)
        {
            throw new BootImageException("Only one partition can be the bootloader");
        }

        if (boots.Count == 1 && image.Partitions[0] != boots[0])
        {
            throw new BootImageException("The bootloader must be the first partition");
        }

        if (image.PmuFirmware is not null && boots.Count == 0)
        {
            throw new BootImageException("PMU firmware requires a bootloader partition");
        }

        if (image.Arch == BootArch.Zynq && image.PmuFirmware is not null)
        {
            throw new BootImageException("PMU firmware exists only on ZynqMP");
        }

        foreach (var p in image.Partitions)
        {
            if (p.Data.Length == 0)
            {
                throw new BootImageException($"Partition '{p.ImageName}' is empty");
            }

            if (image.Arch == BootArch.Zynq && (p.LoadAddress > uint.MaxValue || p.ExecAddress > uint.MaxValue))
            {
                throw new BootImageException($"Partition '{p.ImageName}': Zynq addresses are 32-bit");
            }
        }
    }

    private static Placed Prepare(BootImage image, BootPartition p, int partitionNumber, bool sizesOnly)
    {
        var arch = image.Arch;
        if (p.Raw is StoredLengths raw)
        {
            var bytes = PadToWord(p.Data);
            if (raw.TotalWords * 4L != bytes.Length)
            {
                raw = raw with { TotalWords = (uint)(bytes.Length / 4) };
            }

            return new Placed { Partition = p, Bytes = bytes, Attributes = p.Attributes, Lengths = raw };
        }

        byte[] data = p.Data;
        uint attributes = p.Attributes;
        if (arch == BootArch.Zynq)
        {
            uint head = 0, tail = 0;
            if (PartitionAttributes.GetDestinationDevice(arch, attributes) != DestinationDevice.PL)
            {
                head = (uint)(p.LoadAddress % 4);
                uint rem = (uint)((p.LoadAddress + (ulong)data.Length) % 4);
                tail = rem == 0 ? 0 : 4 - rem;
            }

            attributes = (attributes & ~0xFu) | (head << 2) | tail;
            if (head != 0)
            {
                var withHead = new byte[head + data.Length];
                data.CopyTo(withHead, (int)head);
                data = withHead;
            }
        }

        if (p.IsBootloader && image.PmuFirmware is { } pmu)
        {
            var joined = new byte[BootLayout.Align(pmu.Length, 4) + data.Length];
            pmu.CopyTo(joined, 0);
            data.CopyTo(joined, BootLayout.Align(pmu.Length, 4));
            data = joined;
        }

        var padded = PadToWord(data);
        uint words = (uint)(padded.Length / 4);
        uint checksum = PartitionAttributes.ChecksumType(attributes);
        bool auth = PartitionAttributes.IsAuthenticated(attributes);
        uint plainWords = words;
        int encryptedPmu = -1;
        if (p.Encrypt)
        {
            (padded, encryptedPmu) = sizesOnly ? EncryptedSize(image, p, padded) : EncryptPartition(image, p, padded, partitionNumber);
            words = (uint)(padded.Length / 4);
            if (arch == BootArch.ZynqMP)
            {
                attributes = PartitionAttributes.Set(attributes, PartitionAttributes.EncryptionShift, 1, 1);
            }
        }

        if (checksum == 0 && !auth)
        {
            return new Placed
            {
                Partition = p, Bytes = padded, Attributes = attributes, Lengths = new StoredLengths(words, plainWords, words),
                Encrypted = p.Encrypt, EncryptedPmuLength = encryptedPmu,
            };
        }

        uint expected = arch == BootArch.Zynq ? 1u : 3u;
        if (checksum != 0 && checksum != expected)
        {
            throw new BootImageException($"Partition '{p.ImageName}': {(arch == BootArch.Zynq ? "Zynq-7000 supports MD5" : "ZynqMP supports SHA3")} checksums only");
        }

        if (checksum != 0 && p.IsBootloader && arch == BootArch.Zynq)
        {
            throw new BootImageException("The Zynq-7000 FSBL can't have a checksum (as in bootgen)");
        }

        if (checksum != 0 && p.Encrypt && arch == BootArch.ZynqMP)
        {
            throw new BootImageException($"Partition '{p.ImageName}': a checksum can't be combined with encryption (as in bootgen)");
        }

        if (checksum != 0 && p.IsBootloader && auth)
        {
            throw new BootImageException("The FSBL can have a checksum or authentication, not both");
        }

        if (auth && !sizesOnly && (image.Security?.PrimaryKey is null || image.Security.SecondaryKey is null))
        {
            throw new BootImageException($"Partition '{p.ImageName}' is to be authenticated: give the primary and secondary secret keys (pskfile, sskfile)");
        }

        bool bootChecksum = checksum != 0 && p.IsBootloader;
        if (bootChecksum)
        {
            var withSum = new byte[padded.Length + Secure.SecureImageSigner.ChecksumSize(checksum)];
            padded.CopyTo(withSum, 0);
            return new Placed
            {
                Partition = p, Bytes = withSum, Attributes = attributes, ChecksumKind = checksum, BootChecksum = true,
                Lengths = new StoredLengths(words, plainWords, (uint)(withSum.Length / 4)), Encrypted = p.Encrypt, EncryptedPmuLength = encryptedPmu,
            };
        }

        if (!auth)
        {
            return new Placed
            {
                Partition = p, Bytes = padded, Attributes = attributes, ChecksumKind = checksum, Lengths = new StoredLengths(words, plainWords, words),
                Encrypted = p.Encrypt, EncryptedPmuLength = encryptedPmu,
            };
        }

        bool bitstream = PartitionAttributes.GetDestinationDevice(arch, attributes) == DestinationDevice.PL;
        if (bitstream && arch == BootArch.ZynqMP)
        {
            // Bitstreams are signed in 8 MB blocks (authentication block size field 2).
            attributes = PartitionAttributes.Set(attributes, PartitionAttributes.AuthBlockShift, 7, 2);
        }

        int certCount = Secure.SecureImageSigner.CertificateCount(arch, bitstream, padded.Length);
        int certOffset = (int)BootLayout.Align(padded.Length, BootLayout.Alignment);
        var signed = new byte[certOffset + (certCount * Secure.SecureImageSigner.CertificateSize(arch))];
        signed.AsSpan().Fill(0xFF);
        padded.CopyTo(signed, 0);
        return new Placed
        {
            Partition = p, Bytes = signed, Attributes = attributes, ChecksumKind = checksum, CertOffset = certOffset, CertCount = certCount,
            Lengths = new StoredLengths(words, plainWords, (uint)(signed.Length / 4)), Encrypted = p.Encrypt, EncryptedPmuLength = encryptedPmu,
        };
    }

    /// <summary>A buffer of the size <see cref="EncryptPartition"/> returns (the contents don't matter for a layout).</summary>
    private static (byte[] Bytes, int EncryptedPmu) EncryptedSize(BootImage image, BootPartition p, byte[] padded)
    {
        if (image.Arch == BootArch.Zynq)
        {
            int input = (padded.Length + 8 + 63) / 64 * 64;
            return (new byte[140 + 64 + input + 64 + 256 + 64 + 32 + 32 + 32 + 64], -1);
        }

        if (p.IsBootloader && image.PmuFirmware is { } pmu)
        {
            int pmuLength = (int)BootLayout.Align(pmu.Length, 4);
            return (new byte[padded.Length + (2 * Secure.ZynqMPEncryption.Overhead)], pmuLength + Secure.ZynqMPEncryption.Overhead);
        }

        return (new byte[padded.Length + Secure.ZynqMPEncryption.Overhead], -1);
    }

    /// <summary>Encrypts the stored bytes of a partition (ZynqMP FSBL: the PMU firmware and the FSBL separately).</summary>
    private static (byte[] Bytes, int EncryptedPmu) EncryptPartition(BootImage image, BootPartition p, byte[] padded, int partitionNumber)
    {
        var security = image.Security;
        if (security is null || security.KeySource == Secure.AesKeySource.None)
        {
            throw new BootImageException($"Partition '{p.ImageName}' is to be encrypted: set the key source (keysrc_encryption)");
        }

        if (image.Arch == BootArch.Zynq)
        {
            var keys = security.AesKeys ?? throw new BootImageException($"Partition '{p.ImageName}' is to be encrypted: give the AES key file (aeskeyfile)");
            if (PartitionAttributes.GetDestinationDevice(BootArch.Zynq, p.Attributes) == DestinationDevice.PL)
            {
                // Not checked against bootgen (its build at hand fails on it): refused rather than guessed.
                throw new BootImageException($"Partition '{p.ImageName}': encrypting Zynq-7000 bitstreams is not supported");
            }

            return (Secure.ZynqEncryption.Encrypt(padded, keys, security.KeySource), -1);
        }

        var mpKeys = p.AesKeys ?? throw new BootImageException($"Partition '{p.ImageName}' is to be encrypted: give its AES key file (aeskeyfile=…)");
        if (p.IsBootloader && image.PmuFirmware is { } pmu)
        {
            int pmuLength = (int)BootLayout.Align(pmu.Length, 4);
            var encPmu = Secure.ZynqMPEncryption.Encrypt(padded.AsSpan(0, pmuLength), mpKeys, partitionNumber, bootloader: true);
            var encFsbl = Secure.ZynqMPEncryption.Encrypt(padded.AsSpan(pmuLength), mpKeys, partitionNumber, bootloader: true);
            var joined = new byte[encPmu.Length + encFsbl.Length];
            encPmu.CopyTo(joined, 0);
            encFsbl.CopyTo(joined, encPmu.Length);
            return (joined, encPmu.Length);
        }

        if (PartitionAttributes.GetDestinationDevice(BootArch.ZynqMP, p.Attributes) == DestinationDevice.PL)
        {
            // The CSU decrypts a bitstream into the PCAP as is: it is encrypted big-endian (bootgen does the same).
            var swapped = (byte[])padded.Clone();
            for (int i = 0; i + 4 <= swapped.Length; i += 4)
            {
                Array.Reverse(swapped, i, 4);
            }

            padded = swapped;
        }

        return (Secure.ZynqMPEncryption.Encrypt(padded, mpKeys, partitionNumber, p.IsBootloader), -1);
    }

    private static uint Relocate(BootPartition p, uint oldWordOffset, long newPosition, List<string> warnings, string what)
    {
        if (oldWordOffset == 0)
        {
            return 0;
        }

        long old = oldWordOffset * 4L;
        if (p.IsRaw && p.SourcePosition >= 0 && old >= p.SourcePosition && old < p.SourcePosition + p.Data.Length)
        {
            return (uint)((newPosition + (old - p.SourcePosition)) / 4);
        }

        warnings.Add($"Partition '{p.ImageName}': the {what} offset can't be kept and was cleared.");
        return 0;
    }

    private static byte[] PadToWord(byte[] data)
    {
        if (data.Length % 4 == 0)
        {
            return data;
        }

        var r = new byte[BootLayout.Align(data.Length, 4)];
        data.CopyTo(r, 0);
        return r;
    }

    /// <summary>~sum of 32-bit words.</summary>
    public static uint Checksum(ReadOnlySpan<uint> words)
    {
        uint sum = 0;
        foreach (uint w in words)
        {
            sum += w;
        }

        return ~sum;
    }

    /// <summary>
    /// Image name as stored in an image header: bytes in big-endian 32-bit words, one zero word as terminator
    /// (two when the length is a multiple of 4), then 0xFF up to 48 bytes.
    /// </summary>
    public static byte[] EncodeName(string name, List<string>? warnings = null)
    {
        byte[] raw = Encoding.UTF8.GetBytes(name);
        if (raw.Length > BootLayout.MaxImageNameLength)
        {
            warnings?.Add($"Image name '{name}' is longer than {BootLayout.MaxImageNameLength} bytes and was truncated.");
            raw = raw.AsSpan(0, BootLayout.MaxImageNameLength).ToArray();
        }

        var field = new byte[48];
        field.AsSpan().Fill(0xFF);
        int padded = (int)BootLayout.Align(raw.Length, 4);
        var tmp = new byte[padded];
        raw.CopyTo(tmp, 0);
        for (int i = 0; i < padded; i += 4)
        {
            field[i] = tmp[i + 3];
            field[i + 1] = tmp[i + 2];
            field[i + 2] = tmp[i + 1];
            field[i + 3] = tmp[i];
        }

        int terminators = raw.Length % 4 == 0 ? 2 : 1;
        field.AsSpan(padded, terminators * 4).Clear();
        return field;
    }

    private static void WriteWords(byte[] buf, long at, uint[] words)
    {
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan((int)at + i * 4), words[i]);
        }
    }
}
