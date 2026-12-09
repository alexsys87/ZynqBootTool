using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace ZynqBootTool.Core.Secure;

/// <summary>
/// Zynq-7000 partition encryption, a port of bootgen's DataStreamEncryption: a configuration stream header
/// (sync word, CBC IV, encrypted length), then AES-256-CBC over the HMAC-SHA256 framed data
/// (iPad, PCAP loop-back header and data padded with NOPs, pad1, 2048-bit gap, oPad, digest gap, pad2, HMAC),
/// then 16 NOPs. Words are little-endian; AES runs on bit-reversed words, as the PCAP does.
/// </summary>
public static class ZynqEncryption
{
    private const uint Nop = 0x20000000;
    private const int IpadSize = 64, Pad1Size = 64, GapSize = 256, OpadSize = 64, DigestSize = 32, Pad2Size = 32;

    private static readonly uint[] StreamHeader =
    {
        0xFFFFFFFF, 0xFFFFFFFF, 0x000000BB, 0x11220044, 0xFFFFFFFF, 0xFFFFFFFF, 0xAA995566, 0x20000000,
        0x3000C001, 0x00000040, 0x3000A001, 0x00000040, 0x20000000, 0x20000000, 0x20000000, 0x20000000,
        0x20000000, 0x20000000, 0x20000000, 0x20000000, 0x20000000, 0x20000000, 0x20000000, 0x20000000,
        0x20000000, 0x20000000, 0x20000000, 0x20000000, 0x30016004, 0x00000000, 0x00000000, 0x00000000,
        0x00000000, 0x30034001, 0x00000000,
    };

    /// <summary>Encrypts partition data (a multiple of 4 bytes) that the FSBL loads through the PCAP loop-back.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> data, AesKeyFile keys, AesKeySource source)
    {
        if (data.Length % 4 != 0)
        {
            throw new ArgumentException("data must be a multiple of 4 bytes", nameof(data));
        }

        var key = keys.Keys[0];
        var cbc = keys.StartCbc ?? throw new Boot.BootImageException("'Key StartCBC' is missing in the AES key file");
        var hmacKey = keys.Hmac ?? throw new Boot.BootImageException("'Key HMAC' is missing in the AES key file");

        // Input stream: PCAP loop-back header, data, NOPs to 512 bits.
        int inputLength = (data.Length + 8 + 63) / 64 * 64;
        var input = new byte[inputLength];
        const int at = 8;
        Put(input, 0, 0x3001E000);
        Put(input, 4, 0x50000000 | ((uint)(data.Length / 4) & 0x7FFFFFF));

        data.CopyTo(input.AsSpan(at));
        for (int i = at + data.Length; i < inputLength; i += 4)
        {
            Put(input, i, Nop);
        }

        int streamLength = IpadSize + inputLength + Pad1Size + GapSize + OpadSize + DigestSize + Pad2Size + DigestSize;

        // Clear stream header: decryption on, key source, CBC IV, encrypted length.
        var header = new byte[StreamHeader.Length * 4];
        for (int i = 0; i < StreamHeader.Length; i++)
        {
            Put(header, i * 4, StreamHeader[i]);
        }

        uint sourceBit = source == AesKeySource.EfuseRed ? 0x80000000 : 0;
        Put(header, 44, sourceBit | 0x40);
        for (int i = 0; i < 16; i += 4)
        {
            Put(header, 116 + i, BinaryPrimitives.ReadUInt32BigEndian(cbc.AsSpan(i)));
        }

        Put(header, 136, (uint)(streamLength / 4));

        // HMAC framing.
        var ipad = IoPad(0x36, hmacKey);
        var opad = IoPad(0x5C, hmacKey);
        var pad1 = new byte[Pad1Size];
        Put(pad1, 0, 0x80000000);
        PutLength(pad1, (ulong)(IpadSize + inputLength) * 8);
        var pad2 = new byte[Pad2Size];
        Put(pad2, 0, 0x80000000);
        PutLength(pad2, (ulong)(OpadSize + DigestSize) * 8);

        var first = new uint[8];
        Sha256Words(ipad, first, true);
        Sha256Words(input, first, false);
        Sha256Words(pad1, first, false);
        var firstAndPad2 = new byte[DigestSize + Pad2Size];
        for (int i = 0; i < 8; i++)
        {
            Put(firstAndPad2, i * 4, first[i]);
        }

        pad2.CopyTo(firstAndPad2, DigestSize);
        var hmac = new uint[8];
        Sha256Words(opad, hmac, true);
        Sha256Words(firstAndPad2, hmac, false);
        var hmacBytes = new byte[DigestSize];
        for (int i = 0; i < 8; i++)
        {
            Put(hmacBytes, i * 4, hmac[i]);
        }

        // Encrypt iPad … HMAC as one CBC chain.
        var plain = new byte[streamLength];
        int p = 0;
        foreach (var part in new[] { ipad, input, pad1, new byte[GapSize], opad, new byte[DigestSize], pad2, hmacBytes })
        {
            part.CopyTo(plain, p);
            p += part.Length;
        }

        var cipher = AesCbcReversed(plain, key, cbc);

        // Header, encrypted stream, 16 NOPs. (bootgen also pads its buffer with NOPs to 32 bytes but keeps
        // the partition length without them.)
        int length = header.Length + streamLength + 64;
        var output = new byte[length];
        header.CopyTo(output, 0);
        cipher.CopyTo(output, header.Length);
        for (int i = header.Length + streamLength; i < output.Length; i += 4)
        {
            Put(output, i, Nop);
        }

        return output;
    }

    /// <summary>iPad/oPad: 64 bytes of <paramref name="fill"/> with the HMAC key words XORed into the first half.</summary>
    private static byte[] IoPad(byte fill, byte[] hmacKey)
    {
        var pad = new byte[64];
        pad.AsSpan().Fill(fill);
        uint f = (uint)(fill * 0x01010101);
        for (int i = 0; i < 8; i++)
        {
            Put(pad, i * 4, f ^ BinaryPrimitives.ReadUInt32BigEndian(hmacKey.AsSpan(i * 4)));
        }

        return pad;
    }

    private static void PutLength(byte[] pad, ulong bits)
    {
        Put(pad, pad.Length - 8, (uint)(bits >> 32));
        Put(pad, pad.Length - 4, (uint)bits);
    }

    private static void Put(byte[] b, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);

    /// <summary>
    /// AES-256-CBC where each 32-bit little-endian word is bit-reversed before and after the cipher (bootgen's
    /// AES_Encrypt): block bytes are the big-endian bytes of the reversed words; the IV words are read big-endian.
    /// </summary>
    private static byte[] AesCbcReversed(byte[] plain, byte[] key, byte[] cbc)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var output = new byte[plain.Length];
        Span<byte> block = stackalloc byte[16];
        Span<byte> chain = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(chain[(i * 4)..], Reverse(BinaryPrimitives.ReadUInt32BigEndian(cbc.AsSpan(i * 4))));
        }

        for (int offset = 0; offset < plain.Length; offset += 16)
        {
            for (int i = 0; i < 4; i++)
            {
                uint w = Reverse(BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(offset + (i * 4))));
                BinaryPrimitives.WriteUInt32BigEndian(block[(i * 4)..], w ^ BinaryPrimitives.ReadUInt32BigEndian(chain[(i * 4)..]));
            }

            aes.EncryptEcb(block, chain, PaddingMode.None);
            for (int i = 0; i < 4; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(offset + (i * 4)), Reverse(BinaryPrimitives.ReadUInt32BigEndian(chain[(i * 4)..])));
            }
        }

        return output;
    }

    /// <summary>Reverses the 32 bits of a word.</summary>
    private static uint Reverse(uint v)
    {
        v = ((v >> 1) & 0x55555555) | ((v & 0x55555555) << 1);
        v = ((v >> 2) & 0x33333333) | ((v & 0x33333333) << 2);
        v = ((v >> 4) & 0x0F0F0F0F) | ((v & 0x0F0F0F0F) << 4);
        return BinaryPrimitives.ReverseEndianness(v);
    }

    private static readonly uint[] K =
    {
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    };

    private static readonly uint[] H0 = { 0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19 };

    /// <summary>SHA-256 compression over 64-byte blocks of little-endian words (no padding: the framing has it).</summary>
    private static void Sha256Words(byte[] data, uint[] h, bool init)
    {
        if (init)
        {
            H0.CopyTo(h, 0);
        }

        Span<uint> w = stackalloc uint[64];
        for (int block = 0; block < data.Length; block += 64)
        {
            for (int i = 0; i < 16; i++)
            {
                w[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(block + (i * 4)));
            }

            for (int i = 16; i < 64; i++)
            {
                uint s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = s1 + w[i - 7] + s0 + w[i - 16];
            }

            uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
            for (int i = 0; i < 64; i++)
            {
                uint t1 = hh + (BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25))
                          + ((e & f) ^ (~e & g)) + K[i] + w[i];
                uint t2 = (BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
                hh = g;
                g = f;
                f = e;
                e = d + t1;
                d = c;
                c = b;
                b = a;
                a = t1 + t2;
            }

            h[0] += a;
            h[1] += b;
            h[2] += c;
            h[3] += d;
            h[4] += e;
            h[5] += f;
            h[6] += g;
            h[7] += hh;
        }
    }
}
