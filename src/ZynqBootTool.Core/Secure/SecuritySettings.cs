namespace ZynqBootTool.Core.Secure;

/// <summary>SPK selection of ZynqMP certificates (which eFuse holds the SPK ID that is checked).</summary>
public enum SpkSelect
{
    /// <summary>"spk-efuse": the SPK ID eFuse (default).</summary>
    SpkEfuse = 1,

    /// <summary>"user-efuse": a user eFuse; the SPK ID must be 1..0x100.</summary>
    UserEfuse = 2,
}

/// <summary>
/// Keys and options for the checksums and signatures the writer creates (BIF: pskfile, sskfile, auth_params).
/// Partitions ask for them with their attribute bits: checksum type (12..14) and RSA (15).
/// </summary>
public sealed class SecuritySettings
{
    /// <summary>Primary secret key: signs the SPK.</summary>
    public RsaSigningKey? PrimaryKey { get; set; }

    /// <summary>Secondary secret key: signs the headers and the partitions.</summary>
    public RsaSigningKey? SecondaryKey { get; set; }

    /// <summary>ZynqMP: which PPK eFuse set (0 or 1).</summary>
    public uint PpkSelect { get; set; }

    /// <summary>ZynqMP: SPK ID written to the certificates (checked against the eFuses).</summary>
    public uint SpkId { get; set; }

    public SpkSelect SpkSelect { get; set; } = SpkSelect.SpkEfuse;

    /// <summary>Where the device takes the AES key from (boot header 0x28) when partitions are encrypted.</summary>
    public AesKeySource KeySource { get; set; }

    /// <summary>Zynq: the AES key file of the image (Key 0, StartCBC, HMAC).</summary>
    public AesKeyFile? AesKeys { get; set; }

    public SecuritySettings Clone() => (SecuritySettings)MemberwiseClone();
}
