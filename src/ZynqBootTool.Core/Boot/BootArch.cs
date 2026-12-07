namespace ZynqBootTool.Core.Boot;

/// <summary>Target family of a boot image. Versal (PDI) is a different format and is not handled here.</summary>
public enum BootArch
{
    /// <summary>Zynq-7000 (UG585 / UG821).</summary>
    Zynq,

    /// <summary>Zynq UltraScale+ MPSoC (UG1085 / UG1137).</summary>
    ZynqMP,
}

/// <summary>Error in an input file, a BIF or a boot image.</summary>
public sealed class BootImageException : Exception
{
    public BootImageException(string message) : base(message) { }

    public BootImageException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Constants of the boot image layout, as written by Xilinx bootgen.</summary>
public static class BootLayout
{
    public const uint WidthDetect = 0xAA995566;
    public const uint ImageId = 0x584C4E58; // "XNLX"
    public const uint ArmJumpToSelf = 0xEAFFFFFE;
    public const uint A64JumpToSelf = 0x14000000;
    public const uint ZynqHeaderVersion = 0x01010000;
    public const uint ZynqMPPufShutter = 0x01000020;
    public const uint TableVersion = 0x01020000;
    public const uint BitstreamNop = 0x20000000;

    /// <summary>Size of the boot header (vectors, header, register init, padding).</summary>
    public const int HeaderSize = 0x8C0;

    /// <summary>Offset of the image header table (the boot header points to it at 0x98).</summary>
    public const int ImageHeaderTableOffset = 0x8C0;

    /// <summary>First image header, right after the 64-byte image header table.</summary>
    public const int FirstImageHeaderOffset = 0x900;

    /// <summary>Every header and partition starts on a 64-byte boundary.</summary>
    public const int Alignment = 64;

    public const int ImageHeaderSize = 64;
    public const int PartitionHeaderSize = 64;

    /// <summary>Number of register initialization (address, value) pairs.</summary>
    public const int RegisterInitCount = 256;

    /// <summary>Longest image name that fits an image header with its terminator.</summary>
    public const int MaxImageNameLength = 40;

    /// <summary>Space bootgen reserves for image headers (images).</summary>
    public static int ReservedImageHeaders(BootArch arch) => arch == BootArch.Zynq ? 14 : 32;

    /// <summary>Space bootgen reserves for partition headers, without the null header.</summary>
    public static int ReservedPartitionHeaders(BootArch arch) => arch == BootArch.Zynq ? 41 : 91;

    public static int RegisterInitOffset(BootArch arch) => arch == BootArch.Zynq ? 0xA0 : 0xB8;

    public static long Align(long value, int alignment) => (value + alignment - 1) / alignment * alignment;
}
