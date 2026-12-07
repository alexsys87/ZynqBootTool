using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Payload;

/// <summary>A device tree inside a boot image: a DTB partition or a flat_dt image of a FIT partition.</summary>
public sealed record DeviceTreeLocation(BootPartition Partition, string? FitImage)
{
    public string DisplayName => FitImage is null ? Partition.ImageName : $"{Partition.ImageName} → {FitImage}";
}

/// <summary>Result of compiling edited DTS text.</summary>
public sealed record DtsBuildResult(byte[]? Dtb, IReadOnlyList<DtsDiagnostic> Diagnostics)
{
    public bool Success => Dtb is not null;
}

/// <summary>Finds, reads and replaces device trees in a boot image (DTS code from ItbEditor).</summary>
public static class DeviceTrees
{
    /// <summary>True for a plain DTB (not a FIT, which is a DTB with /images).</summary>
    public static bool IsDtb(byte[] data) => FdtBlob.HasMagic(data) && !FitImage.LooksLikeFit(data);

    public static bool IsFit(byte[] data) => FitImage.LooksLikeFit(data);

    /// <summary>Every device tree in the image, in partition order.</summary>
    public static IReadOnlyList<DeviceTreeLocation> Find(BootImage image)
    {
        var list = new List<DeviceTreeLocation>();
        foreach (var p in image.Partitions)
        {
            if (p.IsRaw || p.IsBootloader || !FdtBlob.HasMagic(p.Data))
            {
                continue;
            }

            if (IsDtb(p.Data))
            {
                list.Add(new DeviceTreeLocation(p, null));
                continue;
            }

            try
            {
                var fit = FitImage.Load(p.Data);
                foreach (var img in fit.Images.Where(FitImage.IsDeviceTree))
                {
                    list.Add(new DeviceTreeLocation(p, img.Name));
                }
            }
            catch (Exception ex) when (ex is FdtException or NotSupportedException or InvalidDataException)
            {
                // A broken FIT is reported by the validator.
            }
        }

        return list;
    }

    /// <summary>DTB bytes at a location (decompressed for a FIT image).</summary>
    public static byte[] Read(DeviceTreeLocation location)
    {
        if (location.FitImage is null)
        {
            return location.Partition.Data;
        }

        var fit = FitImage.Load(location.Partition.Data);
        return FitImage.GetPayload(FindFitImage(fit, location.FitImage));
    }

    /// <summary>
    /// Puts a new DTB at a location. A FIT keeps its layout, its hashes are recalculated and the image is compressed
    /// the way it was. Returns remarks (for example: signatures no longer match).
    /// </summary>
    public static IReadOnlyList<string> Write(DeviceTreeLocation location, byte[] dtb)
    {
        var p = location.Partition;
        if (p.IsRaw)
        {
            throw new BootImageException("The partition is encrypted or signed and can't be changed");
        }

        if (location.FitImage is null)
        {
            p.Data = dtb;
            return Array.Empty<string>();
        }

        var remarks = new List<string>();
        var fit = FitImage.Load(p.Data);
        var node = FindFitImage(fit, location.FitImage);
        string? compression = node.GetString("compression");
        fit.SetData(node, Compression.Compress(compression, dtb), updateHashes: true);
        if (fit.HasSignatures)
        {
            remarks.Add("The FIT is signed: its signatures no longer match and must be renewed (ItbEditor or mkimage -F -k).");
        }

        p.Data = fit.Save(new FitSaveOptions { Layout = fit.OriginalLayout, UpdateHashes = true, UpdateTimestamp = false });
        return remarks;
    }

    /// <summary>DTS text of a DTB, with labels from __symbols__ and phandle references.</summary>
    public static string Decompile(byte[] dtb) => DtsDecompiler.Decompile(dtb);

    /// <summary>
    /// Compiles DTS text. The new blob keeps at least the size of <paramref name="original"/> (free space U-Boot uses to
    /// edit the tree) and gets __symbols__ again if the original had them and the source doesn't carry them itself
    /// (decompiled text does: it compiles back into the same blob).
    /// </summary>
    public static DtsBuildResult Compile(string dts, byte[]? original = null, string? baseDirectory = null)
    {
        bool symbols = false;
        int minSize = 0;
        if (original is not null && FdtBlob.HasMagic(original))
        {
            minSize = (int)FdtBlob.GetTotalSize(original);
            try
            {
                symbols = FdtBlob.Read(original).Root.GetChild("__symbols__") is not null;
            }
            catch (FdtException)
            {
                symbols = false;
            }
        }

        symbols &= !dts.Contains("__symbols__", StringComparison.Ordinal);
        var result = DtsCompiler.Compile(dts, null, new DtsCompileOptions { GenerateSymbols = symbols, BaseDirectory = baseDirectory });
        if (!result.Success || result.Tree is null)
        {
            return new DtsBuildResult(null, result.Diagnostics);
        }

        var blob = FdtBlob.Write(result.Tree, new FdtBlob.WriteOptions { MinSize = minSize });
        return new DtsBuildResult(blob, result.Diagnostics);
    }

    /// <summary>/chosen/bootargs, or null when absent.</summary>
    public static string? GetBootargs(byte[] dtb) => FdtBlob.Read(dtb).FindNode("/chosen")?.GetString("bootargs");

    /// <summary>Sets (or with null removes) /chosen/bootargs, keeping the rest of the blob as it is.</summary>
    public static byte[] SetBootargs(byte[] dtb, string? bootargs)
    {
        var tree = FdtBlob.Read(dtb);
        var chosen = tree.Root.GetOrAddChild("chosen");
        if (bootargs is null)
        {
            chosen.RemoveProperty("bootargs");
        }
        else
        {
            chosen.SetString("bootargs", bootargs);
        }

        return FdtBlob.Write(tree, new FdtBlob.WriteOptions { MinSize = (int)FdtBlob.GetTotalSize(dtb) });
    }

    private static FdtNode FindFitImage(FitImage fit, string name) =>
        fit.Images.FirstOrDefault(i => i.Name == name) ?? throw new BootImageException($"FIT image '{name}' not found");
}
