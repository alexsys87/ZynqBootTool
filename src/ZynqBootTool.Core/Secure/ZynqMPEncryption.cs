using System.Buffers.Binary;
using System.Security.Cryptography;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Secure;

/// <summary>
/// ZynqMP partition encryption as bootgen does it: AES-256-GCM, a 48-byte secure header (next key, next IV,
/// next block length) encrypted with Key 0 and IV 0 (plus the partition number), then the data as one block
/// followed by the (zero) key/IV/length of the next block, each with its 16-byte tag.
/// </summary>
public static class ZynqMPEncryption
{
    private const int TagSize = 16;
    private const int SecureHeaderSize = 48;

    /// <summary>Bytes added to <paramref name="length"/> bytes of data (secure header, block trailer, two tags).</summary>
    public static int Overhead => (2 * TagSize) + (2 * SecureHeaderSize);

    public static byte[] Encrypt(ReadOnlySpan<byte> data, AesKeyFile keys, int partitionNumber, bool bootloader)
    {
        keys.EnsureBlocks(1);
        var key0 = keys.Keys[0];
        var iv = (byte[])keys.Ivs[0].Clone();
        iv[^1] = (byte)(iv[^1] + partitionNumber);
        var key1 = keys.Keys[1];
        var iv1 = keys.Ivs[1];

        // Secure header: the key and IV of block 0 and its length in words. The FSBL keeps Key 0 (a zero key here).
        var header = new byte[SecureHeaderSize];
        if (!bootloader)
        {
            key1.CopyTo(header, 0);
        }

        iv1.CopyTo(header, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44), (uint)(data.Length / 4));

        // Block 0: the data, then the next key, IV and length (all zero: one block only).
        var block = new byte[data.Length + SecureHeaderSize];
        data.CopyTo(block);

        var output = new byte[SecureHeaderSize + TagSize + block.Length + TagSize];
        Seal(key0, iv, header, output.AsSpan(0, SecureHeaderSize + TagSize));
        Seal(bootloader ? key0 : key1, iv1, block, output.AsSpan(SecureHeaderSize + TagSize));
        return output;
    }

    private static void Seal(byte[] key, byte[] iv, byte[] plain, Span<byte> target)
    {
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(iv, plain, target[..plain.Length], target.Slice(plain.Length, TagSize));
    }
}
