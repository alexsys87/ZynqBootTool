using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fit;

// FIT signatures as U-Boot implements them (boot/image-fit-sig.c, boot/fdt_region.c, tools/image-host.c,
// lib/rsa, lib/ecdsa). Image signatures sign the image data; configuration signatures sign regions of
// the flattened blob: the root node, the configuration node and every referenced image with its hash
// nodes, without the image data, plus the strings block.

public enum FitKeyType
{
    Rsa,
    Ecdsa,
}

/// <summary>A FIT "algo" value of a signature node, e.g. "sha256,rsa2048" or "sha384,ecdsa384".</summary>
public sealed record FitSignatureAlgorithm(string Name, string Hash, string Crypto, FitKeyType KeyType, int KeyBits, string? Curve)
{
    /// <summary>Algorithms U-Boot knows (boot/image-sig.c, lib/rsa/rsa-verify.c, lib/ecdsa/ecdsa-verify.c).</summary>
    public static readonly IReadOnlyList<string> Hashes = ["sha1", "sha256", "sha384", "sha512"];

    public static readonly IReadOnlyList<string> Cryptos = ["rsa2048", "rsa3072", "rsa4096", "ecdsa256", "ecdsa384", "ecdsa521"];

    public static readonly IReadOnlyList<string> Paddings = ["pkcs-1.5", "pss"];

    public static bool TryParse(string? algo, out FitSignatureAlgorithm result)
    {
        result = null!;
        if (algo == null) return false;
        var parts = algo.Split(',');
        if (parts.Length != 2 || !Hashes.Contains(parts[0])) return false;
        (FitKeyType type, int bits, string? curve)? crypto = parts[1] switch
        {
            "rsa2048" => (FitKeyType.Rsa, 2048, null),
            "rsa3072" => (FitKeyType.Rsa, 3072, null),
            "rsa4096" => (FitKeyType.Rsa, 4096, null),
            "ecdsa256" => (FitKeyType.Ecdsa, 256, "prime256v1"),
            "ecdsa384" => (FitKeyType.Ecdsa, 384, "secp384r1"),
            "ecdsa521" or "secp521r1" => (FitKeyType.Ecdsa, 521, "secp521r1"),
            _ => null,
        };
        if (crypto is not { } c) return false;
        result = new FitSignatureAlgorithm(algo, parts[0], parts[1], c.type, c.bits, c.curve);
        return true;
    }

    /// <summary>Length of the "value" property: the RSA modulus, or r and s of ECDSA.</summary>
    public int SignatureLength => KeyType == FitKeyType.Rsa ? KeyBits / 8 : 2 * ((KeyBits + 7) / 8);

    public HashAlgorithmName HashName => Hash switch
    {
        "sha1" => HashAlgorithmName.SHA1,
        "sha256" => HashAlgorithmName.SHA256,
        "sha384" => HashAlgorithmName.SHA384,
        _ => HashAlgorithmName.SHA512,
    };

    public override string ToString() => Name;
}

/// <summary>A public key: from a U-Boot control DTB (/signature), a certificate or a PEM file.</summary>
public sealed class FitPublicKey
{
    private FitPublicKey(string name, FitKeyType type, int bits, string source)
    {
        Name = name;
        Type = type;
        Bits = bits;
        Source = source;
    }

    /// <summary>Key name: the "key-name-hint" of a DTB key node, otherwise the file name without extension.</summary>
    public string Name { get; }

    public FitKeyType Type { get; }

    public int Bits { get; }

    public string Source { get; }

    /// <summary>"conf" or "image" for keys from a U-Boot DTB that U-Boot requires.</summary>
    public string? Required { get; private init; }

    /// <summary>"algo" stored with a DTB key.</summary>
    public string? Algo { get; private init; }

    public BigInteger Modulus { get; private init; }
    public BigInteger Exponent { get; private init; }

    /// <summary>OpenSSL short name of the curve: prime256v1, secp384r1 or secp521r1.</summary>
    public string? Curve { get; private init; }

    public byte[]? X { get; private init; }
    public byte[]? Y { get; private init; }

    public override string ToString() => Type == FitKeyType.Rsa ? $"{Name} (RSA-{Bits})" : $"{Name} (ECDSA {Curve})";

    public static FitPublicKey FromRsa(RSAParameters p, string name, string source)
    {
        var n = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
        return new FitPublicKey(name, FitKeyType.Rsa, (int)n.GetBitLength(), source)
        {
            Modulus = n,
            Exponent = new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true),
        };
    }

    public static FitPublicKey FromEcdsa(ECParameters p, string name, string source)
    {
        var curve = CurveName(p.Curve) ?? throw new NotSupportedException("Only the P-256, P-384 and P-521 curves are supported");
        return new FitPublicKey(name, FitKeyType.Ecdsa, CurveBits(curve), source)
        {
            Curve = curve,
            X = p.Q.X,
            Y = p.Q.Y,
        };
    }

    /// <summary>Reads a public key from a certificate (.crt), a PEM public key or a private key file.</summary>
    public static FitPublicKey FromFile(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.ASCII.GetString(bytes);
        if (!text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            // a DER certificate
#if NET9_0_OR_GREATER
            using var der = X509CertificateLoader.LoadCertificate(bytes);
#else
            using var der = new X509Certificate2(bytes);
#endif
            return FromCertificate(der, name, path);
        }
        if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
        {
            using var cert = X509Certificate2.CreateFromPem(text);
            return FromCertificate(cert, name, path);
        }
        using var key = FitSigningKey.TryImport(text, name, path, allowPublic: true);
        return key.PublicKey;
    }

    private static FitPublicKey FromCertificate(X509Certificate2 cert, string name, string source)
    {
        using (var rsa = cert.GetRSAPublicKey())
            if (rsa != null) return FromRsa(rsa.ExportParameters(false), name, source);
        using (var ec = cert.GetECDsaPublicKey())
            if (ec != null) return FromEcdsa(ec.ExportParameters(false), name, source);
        throw new NotSupportedException("The certificate holds neither an RSA nor an ECDSA key");
    }

    /// <summary>Keys of a U-Boot control DTB: the subnodes of /signature (written by "mkimage -K").</summary>
    public static List<FitPublicKey> FromUbootDtb(FdtTree dtb, string source)
    {
        var result = new List<FitPublicKey>();
        if (dtb.Root.GetChild("signature") is not { } sig) return result;
        foreach (var node in sig.Children)
        {
            var name = node.GetString("key-name-hint") ?? node.Name;
            var required = node.GetString("required");
            var algo = node.GetString("algo");
            if (node.GetProperty("rsa,modulus") is { } mod)
            {
                // U-Boot defaults the exponent to 65537 when it is missing
                var e = node.GetProperty("rsa,exponent") is { Value.Length: 8 } ep ? BinaryPrimitives.ReadUInt64BigEndian(ep.Value) : 65537UL;
                var n = new BigInteger(mod.Value, isUnsigned: true, isBigEndian: true);
                result.Add(new FitPublicKey(name, FitKeyType.Rsa, (int)n.GetBitLength(), source)
                {
                    Modulus = n,
                    Exponent = e,
                    Required = required,
                    Algo = algo,
                });
            }
            else if (node.GetString("ecdsa,curve") is { } curve && CurveBits(curve) > 0
                     && node.GetProperty("ecdsa,x-point") is { } xp && node.GetProperty("ecdsa,y-point") is { } yp)
            {
                // stored as u32 words: drop the leading padding bytes, like ecdsa-verify.c fdt_get_key()
                int len = (CurveBits(curve) + 7) / 8;
                if (xp.Value.Length < len || yp.Value.Length < len) continue;
                result.Add(new FitPublicKey(name, FitKeyType.Ecdsa, CurveBits(curve), source)
                {
                    Curve = curve,
                    X = xp.Value[^len..],
                    Y = yp.Value[^len..],
                    Required = required,
                    Algo = algo,
                });
            }
        }
        return result;
    }

    internal static string? CurveName(ECCurve curve) => curve.Oid?.Value switch
    {
        "1.2.840.10045.3.1.7" => "prime256v1",
        "1.3.132.0.34" => "secp384r1",
        "1.3.132.0.35" => "secp521r1",
        _ => curve.Oid?.FriendlyName switch
        {
            "nistP256" or "ECDSA_P256" => "prime256v1",
            "nistP384" or "ECDSA_P384" => "secp384r1",
            "nistP521" or "ECDSA_P521" => "secp521r1",
            _ => null,
        },
    };

    internal static int CurveBits(string curve) => curve switch
    {
        "prime256v1" => 256,
        "secp384r1" => 384,
        "secp521r1" => 521,
        _ => 0,
    };

    internal static ECCurve NamedCurve(string curve) => curve switch
    {
        "prime256v1" => ECCurve.NamedCurves.nistP256,
        "secp384r1" => ECCurve.NamedCurves.nistP384,
        _ => ECCurve.NamedCurves.nistP521,
    };

    /// <summary>True if this key can check signatures of the algorithm (type and size).</summary>
    public bool Fits(FitSignatureAlgorithm algo) =>
        algo.KeyType == Type && (Type == FitKeyType.Rsa ? Bits == algo.KeyBits : CurveBits(Curve!) == algo.KeyBits);

    /// <summary>Checks a signature of <paramref name="hash"/> the way U-Boot does.</summary>
    public bool Verify(FitSignatureAlgorithm algo, string? padding, byte[] hash, byte[] signature)
    {
        if (!Fits(algo) || signature.Length != algo.SignatureLength) return false;
        if (Type == FitKeyType.Ecdsa)
        {
            using var ec = ECDsa.Create(new ECParameters { Curve = NamedCurve(Curve!), Q = new ECPoint { X = X, Y = Y } });
            return ec.VerifyHash(hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        // RSA: m = s^e mod n, then check the padding (lib/rsa/rsa-verify.c)
        var s = new BigInteger(signature, isUnsigned: true, isBigEndian: true);
        if (s >= Modulus) return false;
        var em = BigInteger.ModPow(s, Exponent, Modulus).ToByteArray(isUnsigned: true, isBigEndian: true);
        int k = signature.Length;
        if (em.Length > k) return false;
        var msg = new byte[k];
        em.CopyTo(msg, k - em.Length);
        return padding == "pss" ? VerifyPss(algo, msg, hash) : VerifyPkcs15(algo, msg, hash);
    }

    private static readonly Dictionary<string, byte[]> DigestInfo = new()
    {
        ["sha1"] = Convert.FromHexString("3021300906052b0e03021a05000414"),
        ["sha256"] = Convert.FromHexString("3031300d060960864801650304020105000420"),
        ["sha384"] = Convert.FromHexString("3041300d060960864801650304020205000430"),
        ["sha512"] = Convert.FromHexString("3051300d060960864801650304020305000440"),
    };

    private static bool VerifyPkcs15(FitSignatureAlgorithm algo, byte[] msg, byte[] hash)
    {
        var prefix = DigestInfo[algo.Hash];
        int t = prefix.Length + hash.Length;
        if (msg.Length < t + 11) return false;
        var expected = new byte[msg.Length];
        expected[1] = 1;
        for (int i = 2; i < msg.Length - t - 1; i++) expected[i] = 0xff;
        prefix.CopyTo(expected, msg.Length - t);
        hash.CopyTo(expected, msg.Length - hash.Length);
        return CryptographicOperations.FixedTimeEquals(expected, msg);
    }

    /// <summary>EMSA-PSS verification with the salt length taken from the encoding, as U-Boot does.</summary>
    private bool VerifyPss(FitSignatureAlgorithm algo, byte[] msg, byte[] hash)
    {
        int hLen = hash.Length;
        int emBits = Bits - 1;
        int emLen = (emBits + 7) / 8;
        // the encoded message is the low emLen bytes of the k-byte block
        if (msg.Length - emLen > 0 && msg[0] != 0) return false;
        var em = msg[^emLen..];
        if (emLen < hLen + 2 || em[^1] != 0xbc) return false;
        int dbLen = emLen - hLen - 1;
        var maskedDb = em[..dbLen];
        var h = em[dbLen..^1];
        int unusedBits = 8 * emLen - emBits;
        byte topMask = (byte)(0xff << (8 - unusedBits));
        if (unusedBits > 0 && (maskedDb[0] & topMask) != 0) return false;
        var dbMask = Mgf1(algo.HashName, h, dbLen);
        var db = new byte[dbLen];
        for (int i = 0; i < dbLen; i++) db[i] = (byte)(maskedDb[i] ^ dbMask[i]);
        if (unusedBits > 0) db[0] &= (byte)~topMask;
        int p = 0;
        while (p < dbLen - 1 && db[p] == 0) p++;
        if (db[p] != 1) return false;
        var salt = db[(p + 1)..];
        var mPrime = new byte[8 + hLen + salt.Length];
        hash.CopyTo(mPrime, 8);
        salt.CopyTo(mPrime, 8 + hLen);
        var hPrime = HashData(algo.HashName, mPrime);
        return CryptographicOperations.FixedTimeEquals(h, hPrime);
    }

    private static byte[] Mgf1(HashAlgorithmName hashName, byte[] seed, int length)
    {
        var result = new byte[length];
        var input = new byte[seed.Length + 4];
        seed.CopyTo(input, 0);
        int done = 0;
        for (uint counter = 0; done < length; counter++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(seed.Length), counter);
            var block = HashData(hashName, input);
            int n = Math.Min(block.Length, length - done);
            block.AsSpan(0, n).CopyTo(result.AsSpan(done));
            done += n;
        }
        return result;
    }

    internal static byte[] HashData(HashAlgorithmName name, ReadOnlySpan<byte> data) => name.Name switch
    {
        "SHA1" => SHA1.HashData(data),
        "SHA256" => SHA256.HashData(data),
        "SHA384" => SHA384.HashData(data),
        _ => SHA512.HashData(data),
    };
}

/// <summary>A private key used to sign: RSA (.key) or ECDSA (.pem), PKCS#1, SEC1 or PKCS#8 PEM.</summary>
public sealed class FitSigningKey : IDisposable
{
    private FitSigningKey(string name, string source, RSA? rsa, ECDsa? ec)
    {
        Name = name;
        Source = source;
        Rsa = rsa;
        Ec = ec;
        PublicKey = rsa != null
            ? FitPublicKey.FromRsa(rsa.ExportParameters(false), name, source)
            : FitPublicKey.FromEcdsa(ec!.ExportParameters(false), name, source);
    }

    /// <summary>Key name (matched against "key-name-hint"): the file name without extension.</summary>
    public string Name { get; }

    public string Source { get; }

    public RSA? Rsa { get; }

    public ECDsa? Ec { get; }

    public FitPublicKey PublicKey { get; }

    public static FitSigningKey Load(string path, string? name = null)
    {
        var text = File.ReadAllText(path);
        var key = TryImport(text, name ?? Path.GetFileNameWithoutExtension(path), path, allowPublic: false);
        return key;
    }

    internal static FitSigningKey TryImport(string pem, string name, string source, bool allowPublic)
    {
        if (pem.Contains("ENCRYPTED", StringComparison.Ordinal))
            throw new NotSupportedException("Encrypted private keys are not supported; export the key without a password");
        bool isPrivate = pem.Contains("PRIVATE KEY-----", StringComparison.Ordinal);
        if (!isPrivate && !allowPublic) throw new InvalidDataException("The file holds no private key");
        if (!pem.Contains("EC PRIVATE KEY", StringComparison.Ordinal))
        {
            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(pem);
                return new FitSigningKey(name, source, rsa, null);
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                rsa.Dispose();
            }
        }
        var ec = ECDsa.Create();
        try
        {
            ec.ImportFromPem(pem);
            return new FitSigningKey(name, source, null, ec);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            ec.Dispose();
            throw new InvalidDataException("No RSA or ECDSA key was found in the file", ex);
        }
    }

    /// <summary>Signs a hash: PKCS#1 v1.5 or PSS with the salt as long as the hash (as mkimage does), or ECDSA r||s.</summary>
    public byte[] SignHash(FitSignatureAlgorithm algo, string? padding, byte[] hash)
    {
        if (!PublicKey.Fits(algo))
            throw new InvalidOperationException($"Key '{Name}' ({PublicKey}) does not match the algorithm {algo.Name}");
        if (Rsa != null)
            return Rsa.SignHash(hash, algo.HashName, padding == "pss" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        return Ec!.SignHash(hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void Dispose()
    {
        Rsa?.Dispose();
        Ec?.Dispose();
    }

    /// <summary>
    /// Creates a key pair the way the U-Boot documentation does with openssl: RSA writes &lt;name&gt;.key and a
    /// self-signed &lt;name&gt;.crt (what "mkimage -k" reads), ECDSA writes &lt;name&gt;.pem. Returns the written files.
    /// </summary>
    public static List<string> Generate(string directory, string name, string crypto)
    {
        Directory.CreateDirectory(directory);
        var files = new List<string>();
        if (crypto.StartsWith("rsa", StringComparison.Ordinal))
        {
            int bits = int.Parse(crypto[3..]);
            using var rsa = RSA.Create(bits);
            var keyPath = Path.Combine(directory, name + ".key");
            WriteNew(keyPath, rsa.ExportPkcs8PrivateKeyPem());
            var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
            var crtPath = Path.Combine(directory, name + ".crt");
            WriteNew(crtPath, cert.ExportCertificatePem());
            files.Add(keyPath);
            files.Add(crtPath);
        }
        else
        {
            var curve = crypto switch
            {
                "ecdsa256" => ECCurve.NamedCurves.nistP256,
                "ecdsa384" => ECCurve.NamedCurves.nistP384,
                "ecdsa521" or "secp521r1" => ECCurve.NamedCurves.nistP521,
                _ => throw new NotSupportedException($"Unknown key type {crypto}"),
            };
            using var ec = ECDsa.Create(curve);
            var pemPath = Path.Combine(directory, name + ".pem");
            WriteNew(pemPath, ec.ExportECPrivateKeyPem());
            files.Add(pemPath);
        }
        return files;

        static void WriteNew(string path, string text)
        {
            // never overwrite an existing key
            using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var w = new StreamWriter(f, new UTF8Encoding(false));
            w.Write(text);
            w.Write('\n');
        }
    }
}

public enum FitSignatureStatus
{
    /// <summary>The signature is valid.</summary>
    Valid,

    /// <summary>
    /// Valid only over the node list stored in "hashed-nodes" (U-Boot up to 2025.x); current U-Boot signs
    /// every image the configuration references and rejects it (for example after "sign-images").
    /// </summary>
    ValidLegacyOnly,

    Invalid,

    /// <summary>No key with that name / type was supplied.</summary>
    NoKey,

    /// <summary>The node has no "value" yet.</summary>
    NotSigned,

    Unsupported,

    /// <summary>The configuration cannot be signed or checked (e.g. an image without hash nodes).</summary>
    Error,
}

/// <summary>Result of checking one signature node.</summary>
public sealed record FitSignatureCheck(FdtNode Owner, FdtNode Node, string Algo, string Padding, string? KeyNameHint,
    FitSignatureStatus Status, string? KeyUsed, string? Message)
{
    public bool IsConfiguration => Owner.Parent?.Name == "configurations";
}

/// <summary>Region search, node lists, verification and signing.</summary>
public static class FitSignatures
{
    /// <summary>Properties left out of configuration signatures: image data in any layout.</summary>
    public static readonly string[] ExcludedProperties = ["data", "data-size", "data-position", "data-offset"];

    private static readonly string[] NonImageConfigProperties = ["description", "compatible", "default"];

    public static IEnumerable<FdtNode> SignatureNodes(FdtNode node) =>
        node.Children.Where(c => c.Name.StartsWith("signature", StringComparison.Ordinal));

    /// <summary>All signature nodes of images and configurations, with the node they belong to.</summary>
    public static IEnumerable<(FdtNode Owner, FdtNode Signature)> AllSignatures(FitImage fit) =>
        fit.Images.Concat(fit.Configurations).SelectMany(o => SignatureNodes(o).Select(s => (o, s)));

    // ------------------------------------------------------------------ regions (boot/fdt_region.c)

    /// <summary>
    /// Port of U-Boot's fdt_find_regions(): the parts of the structure block that belong to the included
    /// nodes. Offsets are absolute within the blob.
    /// </summary>
    public static List<(int Offset, int Size)> FindRegions(ReadOnlySpan<byte> fdt, IReadOnlyList<string> include,
        IReadOnlyList<string> excludeProperties, bool addStringTable)
    {
        const uint BeginNode = 1, EndNode = 2, Prop = 3, Nop = 4, End = 9;
        int structOff = (int)BigEndian.ReadU32(fdt, 8);
        int stringsOff = (int)BigEndian.ReadU32(fdt, 12);
        int stringsSize = (int)BigEndian.ReadU32(fdt, 32);
        int structSize = (int)BigEndian.ReadU32(fdt, 36);
        var structBlock = fdt.Slice(structOff, structSize);
        var strings = fdt.Slice(stringsOff, stringsSize);

        var regions = new List<(int Offset, int Size)>();
        var stack = new int[32];
        var path = new StringBuilder();
        int nextOffset = 0, start = -1, depth = -1, want = 0;
        bool expectEnd = false;
        uint tag;
        do
        {
            int include0 = 0;
            int offset = nextOffset;
            tag = NextTag(structBlock, offset, out nextOffset);
            int stopAt = nextOffset;
            if (expectEnd && tag != End) throw new FdtException("Two root nodes in the structure block");

            switch (tag)
            {
                case Prop:
                {
                    include0 = want >= 2 ? 1 : 0;
                    stopAt = offset;
                    uint nameOff = BigEndian.ReadU32(structBlock, offset + 8);
                    var name = CString(strings, (int)nameOff);
                    if (excludeProperties.Contains(name)) include0 = 0;
                    break;
                }
                case Nop:
                    include0 = want >= 2 ? 1 : 0;
                    stopAt = offset;
                    break;
                case BeginNode:
                {
                    depth++;
                    if (depth == stack.Length) throw new FdtException("The tree is nested too deeply");
                    var name = CString(structBlock, offset + 4);
                    if (depth == 0 && name.Length != 0) throw new FdtException("The root node has a name");
                    if (path.Length != 1) path.Append('/');
                    path.Append(name);
                    stack[depth] = want;
                    if (want == 1) stopAt = offset;
                    if (include.Contains(path.ToString())) want = 2;
                    else if (want != 0) want--;
                    else stopAt = offset;
                    include0 = want;
                    break;
                }
                case EndNode:
                {
                    if (depth < 0) throw new FdtException("Unbalanced end of node");
                    include0 = want;
                    want = stack[depth--];
                    // strip the last path component (including its '/')
                    int cut = path.Length;
                    while (cut > 0 && path[--cut] != '/') { }
                    path.Length = cut;
                    if (depth == -1) expectEnd = true;
                    break;
                }
                case End:
                    include0 = 1;
                    break;
                default:
                    throw new FdtException($"Bad structure tag 0x{tag:x}");
            }

            if (include0 != 0 && start == -1)
            {
                // merge with the previous region when it ends right here
                if (regions.Count > 0 && offset == regions[^1].Offset + regions[^1].Size - structOff)
                {
                    start = regions[^1].Offset - structOff;
                    regions.RemoveAt(regions.Count - 1);
                }
                else
                {
                    start = offset;
                }
            }
            if (include0 == 0 && start != -1)
            {
                regions.Add((structOff + start, stopAt - start));
                start = -1;
            }
        } while (tag != End);

        if (nextOffset != structSize) throw new FdtException("The structure block size does not match its contents");
        regions.Add((structOff + start, nextOffset - start + (addStringTable ? stringsSize : 0)));
        return regions;
    }

    private static uint NextTag(ReadOnlySpan<byte> s, int offset, out int next)
    {
        uint tag = BigEndian.ReadU32(s, offset);
        int p = offset + 4;
        switch (tag)
        {
            case 1: // FDT_BEGIN_NODE: skip the name
            {
                int end = s[p..].IndexOf((byte)0);
                if (end < 0) throw new FdtException("Unterminated node name");
                p += end + 1;
                break;
            }
            case 3: // FDT_PROP
                p += 8 + (int)BigEndian.ReadU32(s, p);
                break;
        }
        next = (p + 3) & ~3;
        return tag;
    }

    private static string CString(ReadOnlySpan<byte> s, int offset)
    {
        if (offset < 0 || offset >= s.Length) throw new FdtException("String offset outside of the block");
        int end = s[offset..].IndexOf((byte)0);
        if (end < 0) throw new FdtException("Unterminated string");
        return Encoding.UTF8.GetString(s.Slice(offset, end));
    }

    // ------------------------------------------------------------------ node lists

    /// <summary>
    /// The nodes a configuration signature covers, as current U-Boot computes them
    /// (fit_config_get_signed_nodes): the root, the configuration, and every image named by a
    /// configuration property except description/compatible/default, with its hash nodes, cipher and
    /// dm-verity nodes. "sign-images" is ignored.
    /// </summary>
    public static List<string> SignedNodes(FitImage fit, FdtNode conf)
    {
        var list = new List<string> { "/", conf.Path };
        int imageCount = 0;
        foreach (var prop in conf.Properties)
        {
            if (NonImageConfigProperties.Contains(prop.Name)) continue;
            // fdt_stringlist_count: a value that is not NUL-terminated is no list
            if (prop.Value.Length > 0 && prop.Value[^1] != 0) continue;
            foreach (var uname in prop.AsStringList())
            {
                var image = SubnodeByName(fit.ImagesNode, uname);
                if (image == null) continue;
                list.Add(image.Path);
                int hashes = 0;
                foreach (var h in image.Children.Where(c => c.Name.StartsWith("hash", StringComparison.Ordinal)))
                {
                    list.Add(h.Path);
                    hashes++;
                }
                if (hashes == 0)
                    throw new FitSignatureException($"Image '{image.Name}' of configuration '{conf.Name}' has no hash node; a configuration signature cannot cover it");
                if (SubnodeByName(image, "cipher") is { } cipher) list.Add(cipher.Path);
                if (SubnodeByName(image, "dm-verity") is { } verity) list.Add(verity.Path);
                imageCount++;
            }
        }
        if (imageCount == 0) throw new FitSignatureException($"Configuration '{conf.Name}' references no images");
        return list;
    }

    /// <summary>fdt_subnode_offset(): exact name, or "name@unit" when the name has no unit address.</summary>
    private static FdtNode? SubnodeByName(FdtNode? parent, string name)
    {
        if (parent == null) return null;
        return parent.GetChild(name)
               ?? (name.Contains('@') ? null : parent.Children.FirstOrDefault(c => c.Name.StartsWith(name + "@", StringComparison.Ordinal)));
    }

    private static byte[] HashRegions(FitSignatureAlgorithm algo, ReadOnlySpan<byte> blob, IEnumerable<(int Offset, int Size)> regions)
    {
        using var h = IncrementalHash.CreateHash(algo.HashName);
        foreach (var (offset, size) in regions)
        {
            if (offset < 0 || size < 0 || offset + size > blob.Length) throw new FdtException("Hash region outside of the blob");
            h.AppendData(blob.Slice(offset, size));
        }
        return h.GetHashAndReset();
    }

    /// <summary>Hash of the regions a configuration signature covers, as the verifier computes it.</summary>
    private static byte[] ConfigHashForVerify(FitSignatureAlgorithm algo, ReadOnlySpan<byte> fdt, IReadOnlyList<string> nodes, FdtNode sig)
    {
        var regions = FindRegions(fdt, nodes, ExcludedProperties, addStringTable: false);
        if (sig.GetProperty("hashed-strings") is { } hs)
        {
            if (hs.Value.Length < 8) throw new FitSignatureException("Invalid hashed-strings property");
            uint size = BigEndian.ReadU32(hs.Value, 4);
            if (size > BigEndian.ReadU32(fdt, 32)) throw new FitSignatureException("The hashed strings region is out of bounds");
            regions.Add(((int)BigEndian.ReadU32(fdt, 12), (int)size));
        }
        return HashRegions(algo, fdt, regions);
    }

    // ------------------------------------------------------------------ verification

    /// <summary>
    /// Checks all signature nodes. <paramref name="blob"/> must be the flattened FIT the tree was read from
    /// (configuration signatures cover its bytes); image data is taken from <paramref name="fit"/>.
    /// </summary>
    public static List<FitSignatureCheck> Verify(FitImage fit, byte[] blob, IReadOnlyList<FitPublicKey> keys)
    {
        var fdt = blob.AsSpan(0, (int)Math.Min(blob.Length, FdtBlob.GetTotalSize(blob)));
        var result = new List<FitSignatureCheck>();
        foreach (var (owner, sig) in AllSignatures(fit))
        {
            var algoName = sig.GetString("algo") ?? "";
            var padding = sig.GetString("padding") ?? "pkcs-1.5";
            var hint = sig.GetString("key-name-hint");
            FitSignatureCheck Make(FitSignatureStatus st, string? key = null, string? msg = null) =>
                new(owner, sig, algoName, padding, hint, st, key, msg);

            if (!FitSignatureAlgorithm.TryParse(algoName, out var algo) || !FitSignatureAlgorithm.Paddings.Contains(padding))
            {
                result.Add(Make(FitSignatureStatus.Unsupported));
                continue;
            }
            if (sig.GetProperty("value") is not { Length: > 0 } value)
            {
                result.Add(Make(FitSignatureStatus.NotSigned));
                continue;
            }
            // the named key first, then any key of the right type and size
            var candidates = keys.Where(k => k.Fits(algo)).OrderBy(k => k.Name == hint ? 0 : 1).ToList();
            if (candidates.Count == 0)
            {
                result.Add(Make(FitSignatureStatus.NoKey));
                continue;
            }
            try
            {
                bool isConf = owner.Parent?.Name == "configurations";
                byte[] hash;
                byte[]? legacyHash = null;
                if (isConf)
                {
                    hash = ConfigHashForVerify(algo, fdt, SignedNodes(fit, owner), sig);
                    if (sig.GetProperty("hashed-nodes") is { } hn)
                    {
                        var legacyNodes = hn.AsStringList();
                        legacyHash = ConfigHashForVerify(algo, fdt, legacyNodes, sig);
                    }
                }
                else
                {
                    hash = FitPublicKey.HashData(algo.HashName, FitImage.GetData(owner));
                }

                FitPublicKey? ok = candidates.FirstOrDefault(k => k.Verify(algo, padding, hash, value.Value));
                if (ok != null)
                {
                    result.Add(Make(FitSignatureStatus.Valid, ok.Name));
                    continue;
                }
                ok = legacyHash == null ? null : candidates.FirstOrDefault(k => k.Verify(algo, padding, legacyHash, value.Value));
                result.Add(ok != null ? Make(FitSignatureStatus.ValidLegacyOnly, ok.Name) : Make(FitSignatureStatus.Invalid));
            }
            catch (Exception ex) when (ex is FitSignatureException or FdtException)
            {
                result.Add(Make(FitSignatureStatus.Error, msg: ex.Message));
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ signing

    /// <summary>
    /// Signs every signature node whose "key-name-hint" names one of <paramref name="keys"/> and returns the
    /// saved FIT. Like "mkimage -F -k": hashes and the timestamp are updated first (per
    /// <paramref name="save"/>), image signatures sign the image data, configuration signatures the final
    /// blob. The signatures stay valid in every data layout, and the tree is left signed, so saving it again
    /// without changes gives the same bytes.
    /// </summary>
    public static byte[] SignAndSave(FitImage fit, FitSaveOptions save, IReadOnlyList<FitSigningKey> keys, FitSignOptions? options = null)
    {
        options ??= new FitSignOptions();
        var jobs = new List<(FdtNode Owner, FdtNode Sig, FitSignatureAlgorithm Algo, string Padding, FitSigningKey Key, List<string>? Nodes)>();
        foreach (var (owner, sig) in AllSignatures(fit))
        {
            var hint = sig.GetString("key-name-hint");
            var key = keys.FirstOrDefault(k => k.Name == hint);
            if (key == null) continue; // like mkimage: nodes without a key stay as they are
            var algoName = sig.GetString("algo");
            if (!FitSignatureAlgorithm.TryParse(algoName, out var algo))
                throw new FitSignatureException($"{owner.Name}/{sig.Name}: unsupported algorithm '{algoName}'");
            var padding = sig.GetString("padding") ?? "pkcs-1.5";
            if (!FitSignatureAlgorithm.Paddings.Contains(padding))
                throw new FitSignatureException($"{owner.Name}/{sig.Name}: unsupported padding '{padding}'");
            if (algo.KeyType == FitKeyType.Ecdsa && sig.GetProperty("padding") != null && padding != "pkcs-1.5")
                throw new FitSignatureException($"{owner.Name}/{sig.Name}: padding applies to RSA only");
            if (!key.PublicKey.Fits(algo))
                throw new FitSignatureException($"{owner.Name}/{sig.Name}: key '{key.Name}' ({key.PublicKey}) does not match {algo.Name}");
            bool isConf = owner.Parent?.Name == "configurations";
            jobs.Add((owner, sig, algo, padding, key, isConf ? SignedNodes(fit, owner) : null));
        }
        if (jobs.Count == 0) throw new FitSignatureException("No signature node names one of the loaded keys (key-name-hint)");

        // 1. final hashes and timestamp, and every signature property with its final size, so the blob
        //    layout does not change when the values are filled in
        if (save.UpdateHashes) fit.UpdateAllHashes();
        if (save.UpdateTimestamp)
            fit.Root.SetPropertyFirst("timestamp", BigEndian.U32(save.Timestamp ?? (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        uint now = options.Timestamp ?? save.Timestamp ?? (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var job in jobs)
            WriteSignatureProperties(job.Sig, new byte[job.Algo.SignatureLength], now, options, job.Nodes, stringsSize: 0);

        // 2. sign the embedded layout (as mkimage signs before moving data out with -E)
        var fixedSave = new FitSaveOptions { Layout = FitDataLayout.Embedded, UpdateHashes = false, UpdateTimestamp = false };
        var blob = fit.Save(fixedSave);
        uint stringsSize = BigEndian.ReadU32(blob, 32);
        foreach (var job in jobs)
        {
            byte[] hash;
            if (job.Nodes != null)
            {
                var regions = FindRegions(blob, job.Nodes, ExcludedProperties, addStringTable: true);
                hash = HashRegions(job.Algo, blob, regions);
            }
            else
            {
                hash = FitPublicKey.HashData(job.Algo.HashName, FitImage.GetData(job.Owner));
            }
            var value = job.Key.SignHash(job.Algo, job.Padding, hash);
            WriteSignatureProperties(job.Sig, value, now, options, job.Nodes, stringsSize);
        }

        // 3. the signed blob; its strings block becomes the base of later saves, so names added by other
        //    layouts (data-size, data-offset) are appended after the signed part
        var signed = fit.Save(fixedSave);
        fit.Tree.SourceStrings = FdtBlob.Read(signed).SourceStrings;
        var final = save.Layout == FitDataLayout.Embedded
            ? signed
            : fit.Save(new FitSaveOptions
            {
                Layout = save.Layout,
                BlockAlign = save.BlockAlign,
                ExternalPosition = save.ExternalPosition,
                UpdateHashes = false,
                UpdateTimestamp = false,
            });

        // 4. never hand out a blob whose new signatures do not verify
        var reloaded = FitImage.Load(final);
        var checks = Verify(reloaded, final, keys.Select(k => k.PublicKey).ToList());
        foreach (var job in jobs)
        {
            var c = checks.FirstOrDefault(x => x.Owner.Path == job.Owner.Path && x.Node.Name == job.Sig.Name);
            if (c?.Status != FitSignatureStatus.Valid)
                throw new FitSignatureException($"Internal error: the new signature {job.Owner.Name}/{job.Sig.Name} does not verify ({c?.Status})");
        }
        return final;
    }

    /// <summary>
    /// Signed configuration signatures that signing with <paramref name="keys"/> leaves as they are. They cover
    /// the root properties, so a new FIT timestamp would break them: keep it while this list is not empty
    /// (mkimage -F does not touch the timestamp either, unless -t asks for it).
    /// </summary>
    public static List<(FdtNode Owner, FdtNode Signature)> SignaturesKept(FitImage fit, IReadOnlyList<FitSigningKey> keys) =>
        AllSignatures(fit)
            .Where(x => x.Owner.Parent?.Name == "configurations" && x.Signature.GetProperty("value") is { Length: > 0 })
            .Where(x => keys.All(k => k.Name != x.Signature.GetString("key-name-hint")))
            .ToList();

    /// <summary>Writes the properties mkimage writes (fit_image_write_sig), in its order.</summary>
    private static void WriteSignatureProperties(FdtNode sig, byte[] value, uint timestamp, FitSignOptions o, List<string>? nodes, uint stringsSize)
    {
        // libfdt inserts new properties at the front of a node; existing ones keep their place
        sig.SetPropertyFirst("value", value);
        sig.SetPropertyFirst("signer-name", BigEndian.CString(o.SignerName));
        sig.SetPropertyFirst("signer-version", BigEndian.CString(o.SignerVersion));
        if (!string.IsNullOrEmpty(o.Comment)) sig.SetPropertyFirst("comment", BigEndian.CString(o.Comment));
        sig.SetPropertyFirst("timestamp", BigEndian.U32(timestamp));
        if (nodes != null)
        {
            sig.SetPropertyFirst("hashed-nodes", BigEndian.CStringList(nodes));
            // the first cell is a legacy offset and must be 0
            sig.SetPropertyFirst("hashed-strings", BigEndian.Cells(0, stringsSize));
        }
    }

    /// <summary>Adds a signature node to an image or configuration ("signature-N").</summary>
    public static FdtNode AddSignatureNode(FdtNode owner, string algo, string keyName, string padding = "pkcs-1.5")
    {
        if (!FitSignatureAlgorithm.TryParse(algo, out var a)) throw new FitSignatureException($"Unsupported algorithm '{algo}'");
        int i = 1;
        while (owner.GetChild($"signature-{i}") != null) i++;
        var node = new FdtNode($"signature-{i}");
        node.SetString("algo", algo);
        node.SetString("key-name-hint", keyName);
        if (a.KeyType == FitKeyType.Rsa && padding == "pss") node.SetString("padding", "pss");
        owner.AddChild(node);
        return node;
    }

    // ------------------------------------------------------------------ U-Boot control DTB

    /// <summary>
    /// Writes a public key into a U-Boot control DTB like "mkimage -K": /signature/key-&lt;name&gt; for RSA,
    /// /signature/&lt;name&gt; for ECDSA. <paramref name="required"/> is "conf", "image" or null.
    /// </summary>
    public static FdtNode AddKeyToUbootDtb(FdtTree dtb, FitPublicKey key, string keyName, string algo, string? required)
    {
        if (!FitSignatureAlgorithm.TryParse(algo, out var a) || !key.Fits(a))
            throw new FitSignatureException($"Key {key} does not match {algo}");
        // libfdt adds new subnodes in front of the existing ones
        var sigNode = dtb.Root.GetChild("signature") ?? dtb.Root.AddChild(new FdtNode("signature"), 0);
        var nodeName = key.Type == FitKeyType.Rsa ? $"key-{keyName}" : keyName;
        var node = sigNode.GetChild(nodeName) ?? sigNode.AddChild(new FdtNode(nodeName), 0);

        node.SetPropertyFirst("key-name-hint", BigEndian.CString(keyName));
        if (key.Type == FitKeyType.Rsa)
        {
            var n = key.Modulus;
            int bits = (int)n.GetBitLength();
            var two32 = BigInteger.One << 32;
            // n0_inv = -1 / n mod 2^32, r_squared = (2^bits)^2 mod n (lib/rsa/rsa-sign.c rsa_get_params)
            var inv = ModInverse(n % two32, two32);
            var n0Inv = (uint)(two32 - inv);
            var rSquared = BigInteger.ModPow(BigInteger.One << bits, 2, n);
            node.SetPropertyFirst("rsa,num-bits", BigEndian.U32((uint)bits));
            node.SetPropertyFirst("rsa,n0-inverse", BigEndian.U32(n0Inv));
            node.SetPropertyFirst("rsa,exponent", BigEndian.U64((ulong)key.Exponent));
            node.SetPropertyFirst("rsa,modulus", BigNumWords(n, bits));
            node.SetPropertyFirst("rsa,r-squared", BigNumWords(rSquared, bits));
        }
        else
        {
            node.SetPropertyFirst("ecdsa,curve", BigEndian.CString(key.Curve!));
            node.SetPropertyFirst("ecdsa,x-point", BigNumWords(new BigInteger(key.X, true, true), key.Bits));
            node.SetPropertyFirst("ecdsa,y-point", BigNumWords(new BigInteger(key.Y, true, true), key.Bits));
        }
        node.SetPropertyFirst("algo", BigEndian.CString(algo));
        if (!string.IsNullOrEmpty(required)) node.SetPropertyFirst("required", BigEndian.CString(required));
        return node;
    }

    /// <summary>fdt_add_bignum(): big-endian u32 words, as many as the key needs.</summary>
    private static byte[] BigNumWords(BigInteger value, int bits)
    {
        int words = (bits + 31) / 32;
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = new byte[words * 4];
        if (bytes.Length > result.Length) throw new FitSignatureException("Number too large for the key size");
        bytes.CopyTo(result, result.Length - bytes.Length);
        return result;
    }

    private static BigInteger ModInverse(BigInteger a, BigInteger m)
    {
        BigInteger g = m, x = 0, x1 = 1, a1 = a;
        while (a1 != 0)
        {
            var q = g / a1;
            (g, a1) = (a1, g - q * a1);
            (x, x1) = (x1, x - q * x1);
        }
        if (g != 1) throw new FitSignatureException("The RSA modulus is even");
        return ((x % m) + m) % m;
    }
}

/// <summary>Values written into signature nodes.</summary>
public sealed class FitSignOptions
{
    public string SignerName { get; set; } = "ITB Editor";

    public string SignerVersion { get; set; } = typeof(FitSignatures).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>Optional "comment" property (mkimage -c).</summary>
    public string? Comment { get; set; }

    /// <summary>Signature timestamp; default: the FIT timestamp being written, or now.</summary>
    public uint? Timestamp { get; set; }
}

public sealed class FitSignatureException(string message) : Exception(message);
