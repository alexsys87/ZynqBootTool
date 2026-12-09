using System.Numerics;
using System.Security.Cryptography;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Secure;

/// <summary>
/// An RSA key for boot image authentication: Zynq-7000 uses 2048-bit keys, ZynqMP 4096-bit keys.
/// Loaded from PEM (PKCS#1 or PKCS#8, as openssl writes it; a public key can only be placed in a certificate).
/// Signing is the raw RSA operation on a PKCS#1 v1.5 block, like bootgen, so signatures are byte-identical.
/// </summary>
public sealed class RsaSigningKey
{
    private readonly BigInteger _n;
    private readonly BigInteger _e;
    private readonly BigInteger? _d;
    private readonly BigInteger _p;
    private readonly BigInteger _q;
    private readonly BigInteger _dp;
    private readonly BigInteger _dq;
    private readonly BigInteger _qInv;

    private RsaSigningKey(RSAParameters k, string name)
    {
        Name = name;
        _n = Big(k.Modulus!);
        _e = Big(k.Exponent!);
        Bits = (int)_n.GetBitLength();
        if (k.D is { } d)
        {
            _d = Big(d);
            _p = Big(k.P!);
            _q = Big(k.Q!);
            _dp = Big(k.DP!);
            _dq = Big(k.DQ!);
            _qInv = Big(k.InverseQ!);
        }
    }

    public string Name { get; }

    public int Bits { get; }

    public bool IsPrivate => _d is not null;

    public static RsaSigningKey FromPem(string pem, string name = "key")
    {
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new BootImageException($"{name}: not an RSA key in PEM format ({ex.Message})", ex);
        }

        bool hasPrivate = pem.Contains("PRIVATE KEY", StringComparison.Ordinal);
        return new RsaSigningKey(rsa.ExportParameters(hasPrivate), name);
    }

    public static RsaSigningKey FromFile(string path) => FromPem(File.ReadAllText(path), Path.GetFileName(path));

    /// <summary>Key size the architecture requires, in bytes.</summary>
    public static int KeySize(BootArch arch) => arch == BootArch.Zynq ? 256 : 512;

    public void Check(BootArch arch, bool needPrivate)
    {
        if (Bits != KeySize(arch) * 8)
        {
            throw new BootImageException($"{Name}: {(arch == BootArch.Zynq ? "Zynq-7000 needs a 2048-bit" : "ZynqMP needs a 4096-bit")} RSA key, this one has {Bits} bits");
        }

        if (needPrivate && !IsPrivate)
        {
            throw new BootImageException($"{Name}: a private key is needed to sign");
        }
    }

    /// <summary>
    /// The key as stored in an authentication certificate: modulus, Montgomery extension (R² mod N),
    /// exponent, 60 bytes of padding. Zynq stores the numbers little-endian with R = 2^2048; ZynqMP big-endian
    /// with R = 2^4160, the width of its RSA engine (what bootgen writes).
    /// </summary>
    public byte[] CertificateKey(BootArch arch)
    {
        int size = KeySize(arch);
        bool little = arch == BootArch.Zynq;
        var r = BigInteger.One << (arch == BootArch.Zynq ? 2048 : 4160);
        var ext = BigInteger.ModPow(r, 2, _n);
        var block = new byte[(2 * size) + 4 + 60];
        Put(block.AsSpan(0, size), _n, little);
        Put(block.AsSpan(size, size), ext, little);
        Put(block.AsSpan(2 * size, 4), _e, little);
        return block;
    }

    /// <summary>Signs a hash: PKCS#1 v1.5 block with <paramref name="digestInfo"/>; little- or big-endian signature.</summary>
    public byte[] Sign(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> digestInfo, bool littleEndian)
    {
        if (_d is null)
        {
            throw new BootImageException($"{Name}: a private key is needed to sign");
        }

        int size = (Bits + 7) / 8;
        var em = new byte[size];
        em[1] = 1;
        int ffs = size - 3 - digestInfo.Length - hash.Length;
        em.AsSpan(2, ffs).Fill(0xFF);
        digestInfo.CopyTo(em.AsSpan(3 + ffs));
        hash.CopyTo(em.AsSpan(3 + ffs + digestInfo.Length));
        var m = Big(em);

        // CRT: s = m^d mod n.
        var s1 = BigInteger.ModPow(m % _p, _dp, _p);
        var s2 = BigInteger.ModPow(m % _q, _dq, _q);
        var h = _qInv * (s1 - s2) % _p;
        if (h.Sign < 0)
        {
            h += _p;
        }

        var s = s2 + (h * _q);
        var result = new byte[size];
        Put(result, s, littleEndian);
        return result;
    }

    private static BigInteger Big(ReadOnlySpan<byte> bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);

    private static void Put(Span<byte> target, BigInteger value, bool littleEndian)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        target.Clear();
        bytes.CopyTo(target[(target.Length - bytes.Length)..]);
        if (littleEndian)
        {
            target.Reverse();
        }
    }
}
