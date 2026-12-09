using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Secure;

/// <summary>Where the device takes the AES key from (written to the boot header at 0x28).</summary>
public enum AesKeySource
{
    None,

    /// <summary>bbram_red_key: plain key in battery-backed RAM.</summary>
    BbramRed,

    /// <summary>efuse_red_key: plain key in eFuses.</summary>
    EfuseRed,
}

/// <summary>
/// A bootgen AES key file (.nky). Zynq-7000: "Key 0" (AES-256), "Key StartCBC" (CBC IV), "Key HMAC".
/// ZynqMP: "Key 0"/"IV 0" (device key and the IV of the secure headers), "Key 1"/"IV 1"… for the blocks
/// (key rolling), optionally "Key Opt" (operational key; not supported here).
/// </summary>
public sealed class AesKeyFile
{
    public string? Device { get; set; }

    /// <summary>Key N (index 0 is the device key), 32 bytes each.</summary>
    public List<byte[]> Keys { get; } = new();

    /// <summary>IV N (ZynqMP), 12 bytes each.</summary>
    public List<byte[]> Ivs { get; } = new();

    /// <summary>Zynq: CBC initial vector (16 bytes).</summary>
    public byte[]? StartCbc { get; set; }

    /// <summary>Zynq: HMAC key (32 bytes).</summary>
    public byte[]? Hmac { get; set; }

    public byte[]? KeyOpt { get; set; }

    public static uint KeySourceWord(AesKeySource source) => source switch
    {
        AesKeySource.BbramRed => 0x3A5C3C5A,
        AesKeySource.EfuseRed => 0xA5C3C5A3,
        _ => 0,
    };

    public static AesKeySource ParseKeySource(string text) => text.ToLowerInvariant() switch
    {
        "bbram_red_key" or "bbram" => AesKeySource.BbramRed,
        "efuse_red_key" or "efuse" => AesKeySource.EfuseRed,
        _ => throw new BootImageException($"Key source '{text}' is not supported (bbram_red_key or efuse_red_key; grey, black and PUF keys are not)"),
    };

    public static AesKeyFile Parse(string text, string name = "key file")
    {
        var file = new AesKeyFile();
        int lineNo = 0;
        foreach (var raw in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            lineNo++;
            string line = raw.Trim().TrimEnd(';').Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#'))
            {
                continue;
            }

            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string Where() => $"{name}, line {lineNo}";
            switch (words[0])
            {
                case "Device" when words.Length >= 2:
                    file.Device = words[1];
                    break;
                case "Key" when words.Length >= 3:
                    var value = Hex(words[2], Where());
                    switch (words[1])
                    {
                        case "StartCBC":
                            file.StartCbc = Length(value, 16, "Key StartCBC", Where());
                            break;
                        case "HMAC":
                            file.Hmac = Length(value, 32, "Key HMAC", Where());
                            break;
                        case "Opt":
                            file.KeyOpt = Length(value, 32, "Key Opt", Where());
                            break;
                        default:
                            Set(file.Keys, Index(words[1], Where()), Length(value, 32, "Key " + words[1], Where()));
                            break;
                    }

                    break;
                case "IV" when words.Length >= 3:
                    Set(file.Ivs, Index(words[1], Where()), Length(Hex(words[2], Where()), 12, "IV " + words[1], Where()));
                    break;
                case "Seed" or "Label" or "Context" or "FID":
                    break; // inputs of bootgen's key derivation: the keys themselves are what counts
                default:
                    throw new BootImageException($"{Where()}: unexpected '{line}'");
            }
        }

        if (file.Keys.Count == 0 || file.Keys[0] is null)
        {
            throw new BootImageException($"{name}: 'Key 0' is missing");
        }

        return file;
    }

    /// <summary>Text in bootgen's format.</summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        if (Device is not null)
        {
            sb.Append("Device       ").Append(Device).Append(";\n");
        }

        if (StartCbc is not null || Hmac is not null)
        {
            sb.Append("Key 0        ").Append(Convert.ToHexString(Keys[0])).Append(";\n");
            if (StartCbc is not null)
            {
                sb.Append("Key StartCBC ").Append(Convert.ToHexString(StartCbc)).Append(";\n");
            }

            if (Hmac is not null)
            {
                sb.Append("Key HMAC     ").Append(Convert.ToHexString(Hmac)).Append(";\n");
            }

            return sb.ToString();
        }

        for (int i = 0; i < Math.Max(Keys.Count, Ivs.Count); i++)
        {
            sb.Append('\n');
            if (i < Keys.Count)
            {
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"Key {i}").PadRight(13)).Append(Convert.ToHexString(Keys[i])).Append(";\n");
            }

            if (i < Ivs.Count)
            {
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"IV {i}").PadRight(13)).Append(Convert.ToHexString(Ivs[i])).Append(";\n");
            }
        }

        return sb.ToString();
    }

    /// <summary>New random Zynq key file (Key 0, StartCBC, HMAC).</summary>
    public static AesKeyFile NewZynq(string? device = null)
    {
        var f = new AesKeyFile { Device = device, StartCbc = RandomNumberGenerator.GetBytes(16), Hmac = RandomNumberGenerator.GetBytes(32) };
        f.Keys.Add(RandomNumberGenerator.GetBytes(32));
        return f;
    }

    /// <summary>New ZynqMP key file; Key 0 and IV 0 are shared with the other files of the image.</summary>
    public static AesKeyFile NewZynqMP(byte[]? key0, byte[]? iv0, int blocks, string? device = null)
    {
        var f = new AesKeyFile { Device = device };
        f.Keys.Add(key0 ?? RandomNumberGenerator.GetBytes(32));
        f.Ivs.Add(iv0 ?? RandomNumberGenerator.GetBytes(12));
        f.EnsureBlocks(blocks);
        return f;
    }

    /// <summary>Adds random keys and IVs until there is one pair per block after Key 0 / IV 0.</summary>
    public void EnsureBlocks(int blocks)
    {
        if (Ivs.Count == 0)
        {
            throw new BootImageException("'IV 0' is missing in the AES key file");
        }

        while (Keys.Count < blocks + 1)
        {
            Keys.Add(RandomNumberGenerator.GetBytes(32));
        }

        while (Ivs.Count < blocks + 1)
        {
            Ivs.Add(RandomNumberGenerator.GetBytes(12));
        }
    }

    private static void Set(List<byte[]> list, int index, byte[] value)
    {
        while (list.Count <= index)
        {
            list.Add(null!);
        }

        list[index] = value;
    }

    private static int Index(string text, string where) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int i) && i < 4096
            ? i : throw new BootImageException($"{where}: '{text}' is not a key number");

    private static byte[] Hex(string text, string where)
    {
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            throw new BootImageException($"{where}: '{text}' is not hexadecimal");
        }
    }

    private static byte[] Length(byte[] value, int length, string what, string where) =>
        value.Length == length ? value : throw new BootImageException($"{where}: {what} must be {length * 8} bits");
}
