using System.Globalization;

namespace ZynqBootTool.Core.Boot;

/// <summary>Destination device of a partition (both architectures).</summary>
public enum DestinationDevice
{
    None = 0,
    PS = 1,
    PL = 2,
    Internal = 3,
}

/// <summary>Destination CPU of a ZynqMP partition.</summary>
public enum DestinationCpu
{
    None = 0,
    A53Core0 = 1,
    A53Core1 = 2,
    A53Core2 = 3,
    A53Core3 = 4,
    R5Core0 = 5,
    R5Core1 = 6,
    R5Lockstep = 7,
    Pmu = 8,
}

/// <summary>Owner of a partition: loaded by the FSBL or by U-Boot.</summary>
public enum PartitionOwner
{
    Fsbl = 0,
    UBoot = 1,
}

/// <summary>
/// Bit fields of the partition attribute word. The layout differs between Zynq (UG821 table 3-3) and ZynqMP (UG1137).
/// </summary>
public static class PartitionAttributes
{
    // Zynq
    public const int ZynqTailAlignShift = 0;
    public const int ZynqHeadAlignShift = 2;

    // Both
    public const int DestDeviceShift = 4;
    public const int ChecksumShift = 12;
    public const int RsaShift = 15;
    public const int OwnerShift = 16;

    // ZynqMP
    public const int TrustZoneShift = 0;
    public const int ExceptionLevelShift = 1;
    public const int ExecState32Shift = 3;
    public const int EncryptionShift = 7;
    public const int DestCpuShift = 8;
    public const int BigEndianShift = 18;
    public const int EarlyHandoffShift = 19;
    public const int AuthBlockShift = 20;
    public const int HiVecShift = 23;

    public static uint Get(uint attributes, int shift, uint mask) => (attributes >> shift) & mask;

    public static uint Set(uint attributes, int shift, uint mask, uint value) =>
        (attributes & ~(mask << shift)) | ((value & mask) << shift);

    public static DestinationDevice GetDestinationDevice(BootArch arch, uint attributes) =>
        (DestinationDevice)Get(attributes, DestDeviceShift, arch == BootArch.Zynq ? 0xFu : 0x7u);

    public static uint SetDestinationDevice(BootArch arch, uint attributes, DestinationDevice value) =>
        Set(attributes, DestDeviceShift, arch == BootArch.Zynq ? 0xFu : 0x7u, (uint)value);

    public static bool IsAuthenticated(uint attributes) => Get(attributes, RsaShift, 1) != 0;

    public static bool IsEncrypted(BootArch arch, uint attributes) =>
        arch == BootArch.ZynqMP && Get(attributes, EncryptionShift, 1) != 0;

    public static uint ChecksumType(uint attributes) => Get(attributes, ChecksumShift, 7);

    /// <summary>Human readable list of the fields, for logs and the UI.</summary>
    public static IReadOnlyList<(string Name, string Value)> Describe(BootArch arch, uint a)
    {
        var list = new List<(string, string)>();
        if (arch == BootArch.Zynq)
        {
            list.Add(("Destination device", GetDestinationDevice(arch, a).ToString()));
            list.Add(("Owner", ((PartitionOwner)Get(a, OwnerShift, 3)).ToString()));
            list.Add(("RSA authentication", Get(a, RsaShift, 1) != 0 ? "yes" : "no"));
            list.Add(("Checksum", Get(a, ChecksumShift, 7) switch { 0 => "none", 1 => "MD5", var v => v.ToString(CultureInfo.InvariantCulture) }));
            list.Add(("Head alignment", Get(a, ZynqHeadAlignShift, 3).ToString(CultureInfo.InvariantCulture)));
            list.Add(("Tail alignment", Get(a, ZynqTailAlignShift, 3).ToString(CultureInfo.InvariantCulture)));
        }
        else
        {
            list.Add(("Destination device", GetDestinationDevice(arch, a).ToString()));
            list.Add(("Destination CPU", ((DestinationCpu)Get(a, DestCpuShift, 0xF)).ToString()));
            list.Add(("Exception level", "EL" + Get(a, ExceptionLevelShift, 3).ToString(CultureInfo.InvariantCulture)));
            list.Add(("Execution state", Get(a, ExecState32Shift, 1) != 0 ? "AArch32" : "AArch64"));
            list.Add(("TrustZone", Get(a, TrustZoneShift, 1) != 0 ? "secure" : "non-secure"));
            list.Add(("Owner", ((PartitionOwner)Get(a, OwnerShift, 3)).ToString()));
            list.Add(("Encryption", Get(a, EncryptionShift, 1) != 0 ? "yes" : "no"));
            list.Add(("RSA authentication", Get(a, RsaShift, 1) != 0 ? "yes" : "no"));
            list.Add(("Checksum", Get(a, ChecksumShift, 7) switch { 0 => "none", 3 => "SHA3", var v => v.ToString(CultureInfo.InvariantCulture) }));
            list.Add(("Endianness", Get(a, BigEndianShift, 1) != 0 ? "big" : "little"));
            list.Add(("Early handoff", Get(a, EarlyHandoffShift, 1) != 0 ? "yes" : "no"));
            list.Add(("Hi-vec", Get(a, HiVecShift, 1) != 0 ? "yes" : "no"));
        }
        return list;
    }
}
