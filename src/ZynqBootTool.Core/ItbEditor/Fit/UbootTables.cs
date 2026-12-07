// Generated from U-Boot include/image.h and boot/image.c
namespace ItbEditor.Core.Fit;

/// <summary>An entry of a U-Boot name table: numeric id (legacy uImage), FIT name and description.</summary>
public sealed record UbootTableEntry(int Id, string Name, string Description)
{
    public override string ToString() => $"{Name} — {Description}";
}

/// <summary>U-Boot OS / architecture / image type / compression tables.</summary>
public static class UbootTables
{
    public static readonly IReadOnlyList<UbootTableEntry> Os =
    [
        new(4, "4_4bsd", "4_4BSD"),
        new(25, "arm-trusted-firmware", "ARM Trusted Firmware"),
        new(11, "dell", "Dell"),
        new(28, "efi", "EFI Firmware"),
        new(29, "elf", "ELF Image"),
        new(7, "esix", "Esix"),
        new(3, "freebsd", "FreeBSD"),
        new(21, "integrity", "INTEGRITY"),
        new(0, "invalid", "Invalid OS"),
        new(9, "irix", "Irix"),
        new(5, "linux", "Linux"),
        new(12, "ncr", "NCR"),
        new(2, "netbsd", "NetBSD"),
        new(1, "openbsd", "OpenBSD"),
        new(24, "openrtos", "OpenRTOS"),
        new(27, "opensbi", "RISC-V OpenSBI"),
        new(22, "ose", "Enea OSE"),
        new(23, "plan9", "Plan 9"),
        new(15, "psos", "pSOS"),
        new(16, "qnx", "QNX"),
        new(18, "rtems", "RTEMS"),
        new(10, "sco", "SCO"),
        new(8, "solaris", "Solaris"),
        new(6, "svr4", "SVR4"),
        new(26, "tee", "Trusted Execution Environment"),
        new(17, "u-boot", "U-Boot"),
        new(14, "vxworks", "VxWorks"),
    ];

    public static readonly IReadOnlyList<UbootTableEntry> Arch =
    [
        new(1, "alpha", "Alpha"),
        new(23, "arc", "ARC"),
        new(2, "arm", "ARM"),
        new(22, "arm64", "AArch64"),
        new(17, "avr32", "AVR32"),
        new(16, "blackfin", "Blackfin"),
        new(4, "ia64", "IA64"),
        new(0, "invalid", "Invalid ARCH"),
        new(12, "m68k", "M68K"),
        new(14, "microblaze", "MicroBlaze"),
        new(5, "mips", "MIPS"),
        new(6, "mips64", "MIPS 64 Bit"),
        new(20, "nds32", "NDS32"),
        new(15, "nios2", "NIOS II"),
        new(21, "or1k", "OpenRISC 1000"),
        new(7, "powerpc", "PowerPC"),
        new(7, "ppc", "PowerPC"),
        new(26, "riscv", "RISC-V"),
        new(8, "s390", "IBM S390"),
        new(19, "sandbox", "Sandbox"),
        new(9, "sh", "SuperH"),
        new(10, "sparc", "SPARC"),
        new(11, "sparc64", "SPARC 64 Bit"),
        new(3, "x86", "Intel x86"),
        new(24, "x86_64", "AMD x86_64"),
        new(25, "xtensa", "Xtensa"),
    ];

    public static readonly IReadOnlyList<UbootTableEntry> Type =
    [
        new(13, "aisimage", "Davinci AIS image"),
        new(47, "amlimage", "Amlogic Boot Image"),
        new(18, "atmelimage", "ATMEL ROM-Boot Image"),
        new(39, "copro", "Coprocessor Image"),
        new(42, "fdt_legacy", "legacy Image with Flat Device Tree "),
        new(7, "filesystem", "Filesystem Image"),
        new(5, "firmware", "Firmware"),
        new(32, "firmware_ivt", "Firmware with HABv4 IVT"),
        new(8, "flat_dt", "Flat Device Tree"),
        new(29, "fpga", "FPGA Image"),
        new(17, "gpimage", "TI Keystone SPL Image"),
        new(38, "imx8image", "NXP i.MX8 Boot Image"),
        new(37, "imx8mimage", "NXP i.MX8M Boot Image"),
        new(10, "imximage", "Freescale i.MX Boot Image"),
        new(0, "invalid", "Invalid Image"),
        new(2, "kernel", "Kernel Image"),
        new(14, "kernel_noload", "Kernel Image (no loading done)"),
        new(9, "kwbimage", "Kirkwood Boot Image"),
        new(21, "lpc32xximage", "LPC32XX Boot Image"),
        new(36, "mtk_image", "MediaTek BootROM loadable Image"),
        new(4, "multi", "Multi-File Image"),
        new(16, "mxsimage", "Freescale MXS Boot Image"),
        new(12, "omapimage", "TI OMAP SPL With GP CH"),
        new(15, "pblimage", "Freescale PBL Boot Image"),
        new(33, "pmmc", "TI Power Management Micro-Controller Firmware"),
        new(3, "ramdisk", "RAMDisk Image"),
        new(23, "rkimage", "Rockchip Boot Image"),
        new(24, "rksd", "Rockchip SD Boot Image"),
        new(25, "rkspi", "Rockchip SPI Boot Image"),
        new(6, "script", "Script"),
        new(44, "sfspl", "StarFive SPL Image"),
        new(48, "smtimage", "SpacemiT Boot Image"),
        new(19, "socfpgaimage", "Altera SoCFPGA CV/AV preloader"),
        new(35, "socfpgaimage_v1", "Altera SoCFPGA A10 preloader"),
        new(43, "spkgimage", "Renesas SPKG Image"),
        new(1, "standalone", "Standalone Program"),
        new(34, "stm32image", "STMicroelectronics STM32 Image"),
        new(46, "stm32imagev2", "STMicroelectronics STM32 Image V2.0"),
        new(40, "sunxi_egon", "Allwinner eGON Boot Image"),
        new(41, "sunxi_toc0", "Allwinner TOC0 Boot Image"),
        new(31, "tee", "Trusted Execution Environment Image"),
        new(45, "tfa-bl31", "TFA BL31 Image"),
        new(11, "ublimage", "Davinci UBL image"),
        new(30, "vybridimage", "Vybrid Boot Image"),
        new(20, "x86_setup", "x86 setup.bin"),
        new(26, "zynqimage", "Xilinx Zynq Boot Image"),
        new(28, "zynqmpbif", "Xilinx ZynqMP Boot Image (bif)"),
        new(27, "zynqmpimage", "Xilinx ZynqMP Boot Image"),
    ];

    public static readonly IReadOnlyList<UbootTableEntry> Compression =
    [
        new(2, "bzip2", "bzip2 compressed"),
        new(1, "gzip", "gzip compressed"),
        new(5, "lz4", "lz4 compressed"),
        new(3, "lzma", "lzma compressed"),
        new(4, "lzo", "lzo compressed"),
        new(0, "none", "uncompressed"),
        new(6, "zstd", "zstd compressed"),
    ];

    public static UbootTableEntry? Find(IReadOnlyList<UbootTableEntry> table, string? name) =>
        name == null ? null : table.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    public static UbootTableEntry? Find(IReadOnlyList<UbootTableEntry> table, int id) =>
        table.FirstOrDefault(e => e.Id == id);

    public static string NameOf(IReadOnlyList<UbootTableEntry> table, int id) =>
        Find(table, id)?.Name ?? $"unknown({id})";

    /// <summary>Hash algorithms supported for FIT hash nodes.</summary>
    public static readonly IReadOnlyList<string> HashAlgorithms = ["crc32", "crc16-ccitt", "md5", "sha1", "sha256", "sha384", "sha512"];
}
