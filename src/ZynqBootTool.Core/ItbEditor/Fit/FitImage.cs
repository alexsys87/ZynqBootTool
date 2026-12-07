using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fit;

/// <summary>How image data is stored when a FIT is written.</summary>
public enum FitDataLayout
{
    /// <summary>Data inside "data" properties (default mkimage behaviour).</summary>
    Embedded,

    /// <summary>Data appended after the FDT, referenced by "data-offset" (mkimage -E).</summary>
    External,

    /// <summary>Data at a fixed absolute position, referenced by "data-position" (mkimage -E -p).</summary>
    ExternalAbsolute,
}

public sealed class FitSaveOptions
{
    public FitDataLayout Layout { get; set; } = FitDataLayout.Embedded;

    /// <summary>Block alignment for external data (mkimage -B). 0 = mkimage default (4, flat_dt 8).</summary>
    public int BlockAlign { get; set; }

    /// <summary>Absolute position of external data (mkimage -p) for <see cref="FitDataLayout.ExternalAbsolute"/>.</summary>
    public uint ExternalPosition { get; set; }

    /// <summary>Recompute all hash node values before writing.</summary>
    public bool UpdateHashes { get; set; } = true;

    /// <summary>Set the root "timestamp" property to the current time (or <see cref="Timestamp"/>).</summary>
    public bool UpdateTimestamp { get; set; } = true;

    public uint? Timestamp { get; set; }
}

public enum HashStatus
{
    Ok,
    Mismatch,
    Missing,
    Unsupported,
    NoData,
}

/// <summary>Result of checking one hash or signature node.</summary>
public sealed record FitHashCheck(FdtNode Image, FdtNode Node, string Algo, HashStatus Status, string? Expected, string? Actual);

/// <summary>
/// A U-Boot Flattened Image Tree (FIT / .itb / .ub). Image data is always held in memory
/// as embedded "data" properties; external layouts are resolved on load and recreated on save.
/// </summary>
public sealed class FitImage
{
    public FitImage(FdtTree tree)
    {
        Tree = tree;
    }

    public FdtTree Tree { get; }

    /// <summary>Layout of the file this image was loaded from.</summary>
    public FitDataLayout OriginalLayout { get; private set; } = FitDataLayout.Embedded;

    /// <summary>Total size of the loaded file.</summary>
    public long OriginalFileSize { get; private set; }

    public FdtNode Root => Tree.Root;
    public FdtNode? ImagesNode => Root.GetChild("images");
    public FdtNode? ConfigurationsNode => Root.GetChild("configurations");

    public IReadOnlyList<FdtNode> Images => ImagesNode?.Children ?? (IReadOnlyList<FdtNode>)[];
    public IReadOnlyList<FdtNode> Configurations => ConfigurationsNode?.Children ?? (IReadOnlyList<FdtNode>)[];

    public bool IsFit => ImagesNode != null;

    public string? Description
    {
        get => Root.GetString("description");
        set
        {
            if (value == null) Root.RemoveProperty("description");
            else Root.SetString("description", value);
        }
    }

    public string? DefaultConfiguration
    {
        get => ConfigurationsNode?.GetString("default");
        set
        {
            var conf = EnsureConfigurations();
            if (string.IsNullOrEmpty(value)) conf.RemoveProperty("default");
            else conf.SetString("default", value);
        }
    }

    public DateTimeOffset? Timestamp =>
        Root.GetU32("timestamp") is { } t ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    // ------------------------------------------------------------------ load / create

    public static bool LooksLikeFit(byte[] data)
    {
        if (!FdtBlob.HasMagic(data)) return false;
        try
        {
            return FdtBlob.Read(data).Root.GetChild("images") != null;
        }
        catch
        {
            return false;
        }
    }

    public static FitImage Load(byte[] blob)
    {
        var tree = FdtBlob.Read(blob);
        var fit = new FitImage(tree) { OriginalFileSize = blob.Length };
        uint baseOff = (uint)BigEndian.Align((long)tree.SourceTotalSize, 4);
        bool anyExternal = false, anyAbsolute = false;

        foreach (var img in fit.Images)
        {
            if (img.GetProperty("data") != null) continue;
            var sizeProp = img.GetU32("data-size");
            var pos = img.GetU32("data-position");
            var off = img.GetU32("data-offset");
            if (sizeProp == null || (pos == null && off == null)) continue;
            long start = pos ?? baseOff + (long)off!.Value;
            long size = sizeProp.Value;
            if (start < 0 || start + size > blob.Length)
                throw new FdtException($"External data of image '{img.Name}' (offset 0x{start:x}, size 0x{size:x}) is beyond the end of the file (0x{blob.Length:x})");
            var data = blob.AsSpan((int)start, (int)size).ToArray();

            // put "data" where the external reference was, keep property order tidy
            int idx = img.Properties.FindIndex(p => p.Name is "data-offset" or "data-position" or "data-size");
            img.RemoveProperty("data-offset");
            img.RemoveProperty("data-position");
            img.RemoveProperty("data-size");
            var dp = new FdtProperty("data", data);
            if (idx >= 0 && idx <= img.Properties.Count) img.Properties.Insert(idx, dp);
            else img.Properties.Add(dp);

            anyExternal = true;
            if (pos != null) anyAbsolute = true;
        }
        fit.OriginalLayout = anyAbsolute ? FitDataLayout.ExternalAbsolute : anyExternal ? FitDataLayout.External : FitDataLayout.Embedded;
        fit.ResolveSharedData();
        return fit;
    }

    /// <summary>Creates an empty FIT with /images and /configurations.</summary>
    public static FitImage CreateNew(string description = "U-Boot FIT image", uint addressCells = 1)
    {
        var tree = new FdtTree();
        tree.Root.SetString("description", description);
        tree.Root.SetU32("#address-cells", addressCells);
        tree.Root.AddChild(new FdtNode("images"));
        tree.Root.AddChild(new FdtNode("configurations"));
        return new FitImage(tree);
    }

    /// <summary>Images using "image-data" to share another image's data get a copy of it in memory.</summary>
    public void ResolveSharedData()
    {
        foreach (var img in Images)
        {
            if (img.GetProperty("data") != null) continue;
            var refName = img.GetString("image-data");
            if (refName == null) continue;
            var target = ImagesNode!.GetChild(refName);
            var data = target?.GetProperty("data")?.Value;
            if (data != null) img.SetProperty("data", (byte[])data.Clone());
        }
    }

    public FdtNode EnsureImages() => ImagesNode ?? Root.AddChild(new FdtNode("images"));
    public FdtNode EnsureConfigurations() => ConfigurationsNode ?? Root.AddChild(new FdtNode("configurations"));

    // ------------------------------------------------------------------ data

    public static byte[] GetData(FdtNode image) => image.GetProperty("data")?.Value ?? [];

    public static bool HasData(FdtNode image) => image.GetProperty("data") != null;

    /// <summary>Replaces image data and (optionally) recalculates the image's hashes.</summary>
    public void SetData(FdtNode image, byte[] data, bool updateHashes = true)
    {
        image.SetProperty("data", data);
        if (updateHashes) UpdateHashes(image);
    }

    /// <summary>Returns the decompressed payload of an image when the compression is supported (gzip/none).</summary>
    public static byte[] GetPayload(FdtNode image) =>
        Compression.Decompress(image.GetString("compression"), GetData(image));

    public static string ImageType(FdtNode image) => image.GetString("type") ?? "";

    public static bool IsDeviceTree(FdtNode image) => ImageType(image) is "flat_dt" or "fdt";

    // ------------------------------------------------------------------ images / configurations

    public FdtNode AddImage(string name, string description, string type, string arch, string os, string compression,
        byte[] data, ulong? load = null, ulong? entry = null, IEnumerable<string>? hashAlgos = null)
    {
        var images = EnsureImages();
        if (images.GetChild(name) != null) throw new FdtException($"Image '{name}' already exists");
        var n = new FdtNode(name);
        n.SetString("description", description);
        n.SetProperty("data", data);
        n.SetString("type", type);
        if (!string.IsNullOrEmpty(arch)) n.SetString("arch", arch);
        if (!string.IsNullOrEmpty(os)) n.SetString("os", os);
        n.SetString("compression", string.IsNullOrEmpty(compression) ? "none" : compression);
        if (load is { } l) n.SetProperty("load", EncodeAddress(l));
        if (entry is { } e) n.SetProperty("entry", EncodeAddress(e));
        int i = 1;
        foreach (var algo in hashAlgos ?? ["sha256"])
        {
            var h = new FdtNode($"hash-{i++}");
            h.SetString("algo", algo);
            n.AddChild(h);
        }
        images.AddChild(n);
        UpdateHashes(n);
        return n;
    }

    /// <summary>Encodes an address according to the root #address-cells (1 or 2).</summary>
    public byte[] EncodeAddress(ulong value)
    {
        uint cells = Root.GetU32("#address-cells") ?? 1;
        return cells >= 2 || value > uint.MaxValue ? BigEndian.U64(value) : BigEndian.U32((uint)value);
    }

    public static ulong? DecodeAddress(FdtProperty? p) => p switch
    {
        null => null,
        { Value.Length: 4 } => BigEndian.ReadU32(p.Value, 0),
        { Value.Length: 8 } => BigEndian.ReadU64(p.Value, 0),
        _ => null,
    };

    public void RemoveImage(FdtNode image)
    {
        ImagesNode?.RemoveChild(image);
        foreach (var conf in Configurations)
            foreach (var prop in conf.Properties.ToList())
            {
                if (!IsImageReferenceProperty(prop.Name)) continue;
                var list = prop.AsStringList();
                if (!list.Contains(image.Name)) continue;
                list.RemoveAll(x => x == image.Name);
                if (list.Count == 0) conf.Properties.Remove(prop);
                else prop.Value = BigEndian.CStringList(list);
            }
    }

    public void RenameImage(FdtNode image, string newName)
    {
        if (image.Name == newName) return;
        if (ImagesNode?.GetChild(newName) != null) throw new FdtException($"Image '{newName}' already exists");
        string old = image.Name;
        image.Name = newName;
        foreach (var conf in Configurations)
            foreach (var prop in conf.Properties)
            {
                if (!IsImageReferenceProperty(prop.Name)) continue;
                var list = prop.AsStringList();
                if (!list.Contains(old)) continue;
                prop.Value = BigEndian.CStringList(list.Select(x => x == old ? newName : x));
            }
        foreach (var img in Images)
            if (img.GetString("image-data") == old) img.SetString("image-data", newName);
    }

    public void RenameConfiguration(FdtNode conf, string newName)
    {
        if (conf.Name == newName) return;
        if (ConfigurationsNode?.GetChild(newName) != null) throw new FdtException($"Configuration '{newName}' already exists");
        if (DefaultConfiguration == conf.Name) DefaultConfiguration = newName;
        conf.Name = newName;
    }

    /// <summary>Configuration properties that reference image node names.</summary>
    public static readonly string[] ImageReferenceProperties =
    [
        "kernel", "fdt", "ramdisk", "loadables", "firmware", "fpga", "setup", "standalone", "script", "tee", "tfa-bl31",
    ];

    public static bool IsImageReferenceProperty(string name) => ImageReferenceProperties.Contains(name);

    public FdtNode AddConfiguration(string name, string description, string? kernel = null, string? fdt = null, string? ramdisk = null)
    {
        var confs = EnsureConfigurations();
        if (confs.GetChild(name) != null) throw new FdtException($"Configuration '{name}' already exists");
        var c = new FdtNode(name);
        c.SetString("description", description);
        if (!string.IsNullOrEmpty(kernel)) c.SetString("kernel", kernel);
        if (!string.IsNullOrEmpty(fdt)) c.SetString("fdt", fdt);
        if (!string.IsNullOrEmpty(ramdisk)) c.SetString("ramdisk", ramdisk);
        confs.AddChild(c);
        if (string.IsNullOrEmpty(DefaultConfiguration)) DefaultConfiguration = name;
        return c;
    }

    public void RemoveConfiguration(FdtNode conf)
    {
        ConfigurationsNode?.RemoveChild(conf);
        if (DefaultConfiguration == conf.Name)
            DefaultConfiguration = Configurations.FirstOrDefault()?.Name;
    }

    /// <summary>Names of images referenced by configurations that do not exist.</summary>
    public List<string> FindBrokenReferences()
    {
        var names = new HashSet<string>(Images.Select(i => i.Name));
        var broken = new List<string>();
        foreach (var conf in Configurations)
            foreach (var prop in conf.Properties.Where(p => IsImageReferenceProperty(p.Name)))
                foreach (var r in prop.AsStringList())
                    if (!names.Contains(r)) broken.Add($"{conf.Name}/{prop.Name} → {r}");
        if (DefaultConfiguration is { } d && ConfigurationsNode?.GetChild(d) == null)
            broken.Add($"configurations/default → {d}");
        return broken;
    }

    // ------------------------------------------------------------------ hashes

    public static IEnumerable<FdtNode> HashNodes(FdtNode image) =>
        image.Children.Where(c => c.Name.StartsWith("hash", StringComparison.Ordinal));

    public static IEnumerable<FdtNode> SignatureNodes(FdtNode node) =>
        node.Children.Where(c => c.Name.StartsWith("signature", StringComparison.Ordinal));

    /// <summary>Recomputes all hash values of one image. Returns the number of updated nodes.</summary>
    public static int UpdateHashes(FdtNode image)
    {
        var data = image.GetProperty("data")?.Value;
        if (data == null) return 0;
        int n = 0;
        foreach (var h in HashNodes(image))
        {
            var algo = h.GetString("algo");
            if (algo == null) continue;
            var v = FitHash.Compute(algo, data);
            if (v == null) continue;
            h.SetPropertyFirst("value", v);
            n++;
        }
        return n;
    }

    public int UpdateAllHashes() => Images.Sum(UpdateHashes);

    public List<FitHashCheck> VerifyHashes()
    {
        var result = new List<FitHashCheck>();
        foreach (var img in Images)
        {
            var data = img.GetProperty("data")?.Value;
            foreach (var h in HashNodes(img))
            {
                var algo = h.GetString("algo") ?? "";
                var expected = h.GetProperty("value")?.Value;
                if (data == null)
                {
                    result.Add(new FitHashCheck(img, h, algo, HashStatus.NoData, Hex(expected), null));
                    continue;
                }
                var actual = FitHash.Compute(algo, data);
                if (actual == null) result.Add(new FitHashCheck(img, h, algo, HashStatus.Unsupported, Hex(expected), null));
                else if (expected == null) result.Add(new FitHashCheck(img, h, algo, HashStatus.Missing, null, Hex(actual)));
                else result.Add(new FitHashCheck(img, h, algo, expected.AsSpan().SequenceEqual(actual) ? HashStatus.Ok : HashStatus.Mismatch, Hex(expected), Hex(actual)));
            }
        }
        return result;
    }

    private static string? Hex(byte[]? v) => v == null ? null : Util.Hex.ToHex(v);

    /// <summary>True if any image or configuration carries a signature node.</summary>
    public bool HasSignatures =>
        Images.Any(i => SignatureNodes(i).Any()) || Configurations.Any(c => SignatureNodes(c).Any());

    /// <summary>Removes all signature nodes (images and configurations).</summary>
    public int RemoveSignatures()
    {
        int n = 0;
        foreach (var node in Images.Concat(Configurations))
            foreach (var s in SignatureNodes(node).ToList())
            {
                node.RemoveChild(s);
                n++;
            }
        return n;
    }

    // ------------------------------------------------------------------ save

    public byte[] Save(FitSaveOptions? options = null)
    {
        options ??= new FitSaveOptions();
        if (options.UpdateHashes) UpdateAllHashes();
        if (options.UpdateTimestamp)
        {
            uint ts = options.Timestamp ?? (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Root.SetPropertyFirst("timestamp", BigEndian.U32(ts));
        }

        if (options.Layout == FitDataLayout.Embedded)
            return FdtBlob.Write(Tree);

        var tree = Tree.Clone();
        var fit = new FitImage(tree);
        var buffer = new MemoryStream();
        int maxAlign = 4;
        bool absolute = options.Layout == FitDataLayout.ExternalAbsolute;
        string offProp = absolute ? "data-position" : "data-offset";
        var placed = new Dictionary<string, (uint Offset, uint Size)>();

        foreach (var img in fit.Images)
        {
            int align = options.BlockAlign > 0 ? options.BlockAlign : IsDeviceTree(img) ? 8 : 4;
            maxAlign = Math.Max(maxAlign, align);
            var data = img.GetProperty("data")?.Value;
            if (data == null) continue;

            // images that share another image's data reference the same region
            if (img.GetString("image-data") is { } shared && placed.TryGetValue(shared, out var sp))
            {
                img.RemoveProperty("data");
                img.SetPropertyFirst(offProp, BigEndian.U32(absolute ? options.ExternalPosition + sp.Offset : sp.Offset));
                img.SetPropertyFirst("data-size", BigEndian.U32(sp.Size));
                continue;
            }

            while (buffer.Length % align != 0) buffer.WriteByte(0);
            uint off = (uint)buffer.Length;
            buffer.Write(data);
            img.RemoveProperty("data");
            img.SetPropertyFirst(offProp, BigEndian.U32(absolute ? options.ExternalPosition + off : off));
            img.SetPropertyFirst("data-size", BigEndian.U32((uint)data.Length));
            placed[img.Name] = (off, (uint)data.Length);
        }
        // trailing alignment of the last image (mkimage pads the final image too)
        int lastAlign = fit.Images.Count > 0
            ? (options.BlockAlign > 0 ? options.BlockAlign : IsDeviceTree(fit.Images[^1]) ? 8 : 4)
            : 4;
        while (buffer.Length % lastAlign != 0) buffer.WriteByte(0);

        var fdt = FdtBlob.Write(tree, new FdtBlob.WriteOptions { Align = maxAlign });
        long dataStart = fdt.Length;
        if (absolute)
        {
            if (options.ExternalPosition < fdt.Length)
                throw new FdtException($"External position 0x{options.ExternalPosition:x} overlaps the FIT structure (0x{fdt.Length:x} bytes)");
            dataStart = options.ExternalPosition;
        }
        var result = new byte[dataStart + buffer.Length];
        fdt.CopyTo(result, 0);
        buffer.GetBuffer().AsSpan(0, (int)buffer.Length).CopyTo(result.AsSpan((int)dataStart));
        return result;
    }

    // ------------------------------------------------------------------ description

    /// <summary>Text report similar to "mkimage -l".</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"FIT description: {Description}");
        if (Timestamp is { } ts) sb.AppendLine($"Created:         {ts.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        int i = 0;
        foreach (var img in Images)
        {
            sb.AppendLine($" Image {i++} ({img.Name})");
            sb.AppendLine($"  Description:  {img.GetString("description")}");
            sb.AppendLine($"  Type:         {img.GetString("type")}");
            sb.AppendLine($"  Compression:  {img.GetString("compression") ?? "none"}");
            sb.AppendLine($"  Data Size:    {Util.Hex.Size(GetData(img).Length)}");
            if (img.GetString("arch") is { } a) sb.AppendLine($"  Architecture: {a}");
            if (img.GetString("os") is { } o) sb.AppendLine($"  OS:           {o}");
            if (DecodeAddress(img.GetProperty("load")) is { } l) sb.AppendLine($"  Load Address: 0x{l:x8}");
            if (DecodeAddress(img.GetProperty("entry")) is { } e) sb.AppendLine($"  Entry Point:  0x{e:x8}");
            foreach (var h in HashNodes(img))
                sb.AppendLine($"  Hash algo:    {h.GetString("algo")}\n  Hash value:   {Hex(h.GetProperty("value")?.Value)}");
            foreach (var s in SignatureNodes(img))
                sb.AppendLine($"  Sign algo:    {s.GetString("algo")}:{s.GetString("key-name-hint")}");
        }
        sb.AppendLine($" Default Configuration: '{DefaultConfiguration}'");
        i = 0;
        foreach (var c in Configurations)
        {
            sb.AppendLine($" Configuration {i++} ({c.Name})");
            sb.AppendLine($"  Description:  {c.GetString("description")}");
            foreach (var p in c.Properties.Where(p => IsImageReferenceProperty(p.Name) || p.Name == "compatible"))
                sb.AppendLine($"  {Cap(p.Name) + ":",-13} {string.Join(", ", p.AsStringList())}");
        }
        return sb.ToString();

        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }
}
