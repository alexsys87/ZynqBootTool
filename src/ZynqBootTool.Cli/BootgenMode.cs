using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Inputs;

namespace ZynqBootTool.Cli;

/// <summary>
/// The bootgen command line for the non-secure Zynq/ZynqMP subset:
/// <c>-arch zynq|zynqmp -image boot.bif -o [i] BOOT.BIN [-w [on|off]]</c>, <c>-read [type] BOOT.BIN</c>,
/// <c>-image bit.bif -process_bitstream bin</c>. <c>-p</c> and <c>-log</c> are accepted and ignored.
/// </summary>
internal static class BootgenMode
{
    public const string Usage = """
        bootgen-compatible usage:
          zynqboottool-cli -arch zynq|zynqmp -image boot.bif -o BOOT.BIN [-w [on|off]]
          zynqboottool-cli [-arch zynq|zynqmp] -read [bh|iht|ih|pht] BOOT.BIN
          zynqboottool-cli -arch zynq|zynqmp -image bit.bif -process_bitstream bin

          -arch      zynq (default) or zynqmp; -read detects it when omitted
          -image     BIF file; paths in it are relative to the BIF's folder
          -o         output file ("-o i FILE" is accepted too)
          -w         overwrite an existing output file (bootgen refuses otherwise)
          -read      print the headers of a boot image
          -process_bitstream bin
                     write every bitstream of the BIF as <bitstream file>.bin, the way the image stores it
                     (for the Linux FPGA manager)
          -encrypt bbram|efuse
                     Zynq-7000: AES key source (or [keysrc_encryption] in the BIF)
          -efuseppkbits FILE
                     write the PPK hash for the eFuses
          -p, -log   accepted and ignored
        In the BIF: checksum=md5|sha3, authentication=rsa with [pskfile]/[sskfile] (PEM) and
        [auth_params], encryption=aes with [keysrc_encryption] and [aeskeyfile] (Zynq) or
        aeskeyfile= per partition (ZynqMP); missing key files are created. PUF, grey/black keys,
        operational keys, key rolling blocks and presigned signatures are not supported.

        """;

    private static readonly string[] Unsupported =
    {
        "-generate_hashes", "-generate_keys", "-split", "-fill", "-dual_qspi_mode",
        "-dual_ospi_mode", "-spksignature", "-nonbooting", "-zynqmpes1", "-padimageheader", "-dump", "-dump_dir",
        "-verify", "-verify_kdf", "-bif_help", "-packagename", "-overlay_cdo", "-authenticatedjtag", "-puf4kmode",
        "-image_store", "-pmufw_load_skip", "-read_mode", "-noauthblocks",
    };

    public static int Run(string[] args, CliContext ctx)
    {
        BootArch? arch = null;
        string? bif = null, output = null, read = null, processBitstream = null;
        bool overwrite = false;
        string? encrypt = null, ppkHashFile = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            string Next(string what) => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs {what}");
            switch (a)
            {
                case "-arch":
                    arch = Next("an architecture").ToLowerInvariant() switch
                    {
                        "zynq" => BootArch.Zynq,
                        "zynqmp" => BootArch.ZynqMP,
                        var v => throw new UsageException($"-arch {v}: only zynq and zynqmp are supported"),
                    };
                    break;
                case "-image":
                    bif = Next("a BIF file");
                    break;
                case "-o":
                    output = Next("a file name");
                    if (output == "i" && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        output = args[++i];
                    }

                    break;
                case "-w":
                    overwrite = true;
                    if (i + 1 < args.Length && args[i + 1].ToLowerInvariant() is "on" or "off")
                    {
                        overwrite = args[++i].Equals("on", StringComparison.OrdinalIgnoreCase);
                    }

                    break;
                case "-read":
                    if (i + 1 < args.Length && args[i + 1].ToLowerInvariant() is "bh" or "iht" or "ih" or "pht" or "ac")
                    {
                        i++;
                    }

                    read = Next("a boot image");
                    break;
                case "-process_bitstream":
                    processBitstream = Next("bin").ToLowerInvariant();
                    if (processBitstream != "bin")
                    {
                        throw new UsageException("-process_bitstream: only 'bin' is supported");
                    }

                    break;
                case "-encrypt":
                    encrypt = Next("bbram or efuse");
                    break;
                case "-efuseppkbits":
                    ppkHashFile = Next("a file name");
                    break;
                case "-p":
                case "-log":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        i++;
                    }

                    break;
                case "-h":
                case "-help":
                    ctx.Out.Write(Usage);
                    return 0;
                default:
                    throw Unsupported.Contains(a)
                        ? new CliException($"{args[i]} is not supported (secure boot and advanced bootgen features are not implemented)")
                        : new UsageException($"unknown bootgen option '{args[i]}'");
            }
        }

        if (read is not null)
        {
            var result = BootImageReader.Read(File.ReadAllBytes(read), arch);
            ctx.Out.Write(BootImageReport.Describe(result));
            return 0;
        }

        if (bif is null)
        {
            throw new UsageException("-image is required");
        }

        var a2 = arch ?? BootArch.Zynq;
        if (processBitstream is not null)
        {
            return ProcessBitstreams(bif, a2, ctx);
        }

        if (output is null)
        {
            throw new UsageException("-o is required");
        }

        if (File.Exists(output) && !overwrite)
        {
            throw new CliException($"output file {output} exists; use -w on to overwrite it");
        }

        var log = new List<string>();
        var image = BifBuilder.BuildFromFile(bif, a2, log);
        if (encrypt is not null)
        {
            (image.Security ??= new ZynqBootTool.Core.Secure.SecuritySettings()).KeySource = ZynqBootTool.Core.Secure.AesKeyFile.ParseKeySource(encrypt);
        }

        var written = BootImageWriter.Write(image);
        File.WriteAllBytes(output, written.Bytes);
        foreach (var line in log.Where(l => l.Contains("key file", StringComparison.Ordinal)))
        {
            ctx.Out.WriteLine("[INFO]   : " + line);
        }

        if (ppkHashFile is not null)
        {
            var report = ZynqBootTool.Core.Secure.BootImageVerifier.Verify(written.Bytes, BootImageReader.Read(written.Bytes, image.Arch));
            File.WriteAllText(ppkHashFile, (report.PpkHash ?? throw new CliException("-efuseppkbits: the image is not authenticated")) + "\r\n");
        }
        foreach (var w in written.Warnings)
        {
            ctx.Err.WriteLine("warning: " + w);
        }

        foreach (var issue in BootImageValidator.Validate(image).Where(x => x.Severity != CheckSeverity.Info))
        {
            ctx.Err.WriteLine(issue);
        }

        ctx.Out.WriteLine($"[INFO]   : Bootimage generated successfully: {output} ({written.Bytes.Length} bytes)");
        return 0;
    }

    private static int ProcessBitstreams(string bifPath, BootArch arch, CliContext ctx)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(bifPath)) ?? ".";
        var doc = BifDocument.Parse(File.ReadAllText(bifPath));
        int count = 0;
        foreach (var e in doc.Entries.Where(e => e.File is not null && !e.Has("init") && !e.Has("boot_device") && !e.Has("fsbl_config")))
        {
            string path = Path.IsPathRooted(e.File!) ? e.File! : Path.Combine(dir, e.File!);
            var content = BifBuilder.ReadRelative(dir, e.File!);
            bool pl = string.Equals(e.Get("destination_device")?.Value, "pl", StringComparison.OrdinalIgnoreCase);
            if (!BitstreamFile.IsBitFile(content) && !(pl && BitstreamFile.HasBigEndianSyncWord(content)))
            {
                continue;
            }

            string target = path + ".bin";
            File.WriteAllBytes(target, BitstreamFile.ToPartitionData(content, arch));
            ctx.Out.WriteLine($"[INFO]   : {target}");
            count++;
        }

        if (count == 0)
        {
            throw new CliException($"No bitstream in the BIF file - {bifPath}");
        }

        return 0;
    }
}
