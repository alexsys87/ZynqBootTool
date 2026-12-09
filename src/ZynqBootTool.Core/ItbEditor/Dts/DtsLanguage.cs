using System.Collections.Concurrent;
using System.Text;
using ItbEditor.Core.Fit;

namespace ItbEditor.Core.Dts;

/// <summary>A place in the current document (<see cref="File"/> null) or in another file.</summary>
public sealed record DtsLocation(string? File, int Offset, int Length);

/// <summary>Parsed include files, reused while they do not change on disk.</summary>
public sealed class DtsFileCache
{
    private readonly ConcurrentDictionary<string, (DateTime Time, long Size, DtsSourceModel Model)> _files = new(StringComparer.Ordinal);

    public static DtsFileCache Shared { get; } = new();

    public DtsSourceModel? Get(string path, DtsCompileOptions? options = null)
    {
        try
        {
            if (options?.TextFileProvider?.Invoke(path) is { } virtualText) return DtsSourceModel.Parse(virtualText);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16 << 20) return null;
            if (_files.TryGetValue(path, out var e) && e.Time == info.LastWriteTimeUtc && e.Size == info.Length) return e.Model;
            var model = DtsSourceModel.Parse(File.ReadAllText(path));
            _files[path] = (info.LastWriteTimeUtc, info.Length, model);
            return model;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>A label of the document or of an included file.</summary>
public sealed record DtsLabelSymbol(DtsLabelDefinition Definition, string? File, DtsSourceModel Model);

/// <summary>A macro of the document or of an included header.</summary>
public sealed record DtsMacroSymbol(DtsMacro Macro, string? File);

/// <summary>
/// The symbols visible in a document: its own labels and macros and those of the files it includes
/// (recursively, resolved like the compiler resolves them).
/// </summary>
public sealed class DtsSymbolIndex
{
    private readonly Dictionary<string, DtsLabelSymbol> _labels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DtsMacroSymbol> _macros = new(StringComparer.Ordinal);

    /// <summary>For a file included inside a node body: that node (its top-level nodes are its children).</summary>
    private readonly Dictionary<DtsSourceModel, DtsSourceNode> _includeContext = [];

    /// <summary>Overlay overrides that become "/fragment@N/__overlay__" (dtc's numbering).</summary>
    private readonly Dictionary<DtsSourceNode, string> _fragments = [];

    private DtsSymbolIndex(DtsSourceModel document, string? documentPath)
    {
        Document = document;
        DocumentPath = documentPath;
    }

    public DtsSourceModel Document { get; }
    public string? DocumentPath { get; }

    /// <summary>Included files in the order they are included (depth first), with their resolved paths.</summary>
    public List<(string Path, DtsSourceModel Model)> Files { get; } = [];

    /// <summary>Includes that could not be found.</summary>
    public List<DtsInclude> Missing { get; } = [];

    public IEnumerable<DtsLabelSymbol> Labels => _labels.Values;
    public IEnumerable<DtsMacroSymbol> Macros => _macros.Values;

    /// <summary>Resolved file of an include of the document (or of an included file).</summary>
    public Dictionary<DtsInclude, string> ResolvedIncludes { get; } = [];

    public static DtsSymbolIndex Build(DtsSourceModel document, string? documentPath, DtsCompileOptions? options = null, DtsFileCache? cache = null)
    {
        options ??= new DtsCompileOptions();
        cache ??= DtsFileCache.Shared;
        var index = new DtsSymbolIndex(document, documentPath);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        // included files first: a later definition (the document's) wins, as with redefined macros
        index.AddIncludes(document, documentPath, options, cache, visited, 0);
        index.AddModel(document, null);
        // "/plugin/;" may come from an included file
        index.IsPlugin = document.IsPlugin || index.Files.Any(f => f.Model.IsPlugin);
        if (index.IsPlugin) index.NumberFragments(document);
        return index;
    }

    private void AddIncludes(DtsSourceModel model, string? path, DtsCompileOptions options, DtsFileCache cache, HashSet<string> visited, int depth)
    {
        if (depth > 32) return;
        foreach (var inc in model.Includes)
        {
            var resolved = options.ResolveFile(inc.Path, path, inc.Angle);
            if (resolved == null)
            {
                if (model == Document) Missing.Add(inc);
                continue;
            }
            ResolvedIncludes[inc] = resolved;
            if (!visited.Add(resolved)) continue;
            var sub = cache.Get(resolved, options);
            if (sub == null) continue;
            if (model.NodeAt(inc.Span.Start) is { } context) _includeContext.TryAdd(sub, context);
            AddIncludes(sub, resolved, options, cache, visited, depth + 1);
            Files.Add((resolved, sub));
            AddModel(sub, resolved);
        }
    }

    private void AddModel(DtsSourceModel model, string? file)
    {
        foreach (var l in model.Labels) _labels[l.Name] = new DtsLabelSymbol(l, file, model);
        foreach (var m in model.Macros) _macros[m.Name] = new DtsMacroSymbol(m, file);
    }

    /// <summary>
    /// In an overlay, "&amp;label { }" with a label the overlay has not defined before becomes a fragment, as
    /// does every "&amp;{/path} { }": numbered in source order.
    /// </summary>
    private void NumberFragments(DtsSourceModel plugin)
    {
        var defined = new HashSet<string>(StringComparer.Ordinal);
        var models = Files.GroupBy(f => f.Path).ToDictionary(g => g.Key, g => g.First().Model);
        var seen = new HashSet<DtsSourceModel> { plugin };
        int k = 0;
        // the order after the preprocessor: a top-level #include puts the file's statements in its place
        void Walk(DtsSourceModel m, int depth)
        {
            var events = m.TopNodes.Select(n => (n.Start, Node: (DtsSourceNode?)n, Include: (DtsInclude?)null))
                .Concat(m.Includes.Where(i => m.NodeAt(i.Span.Start) == null).Select(i => (i.Span.Start, Node: (DtsSourceNode?)null, Include: (DtsInclude?)i)))
                .OrderBy(e => e.Start);
            foreach (var (_, top, inc) in events)
            {
                if (inc != null)
                {
                    if (depth < 32 && ResolvedIncludes.TryGetValue(inc, out var file) && models.TryGetValue(file, out var sub) && seen.Add(sub))
                        Walk(sub, depth + 1);
                    continue;
                }
                if (top!.Kind == DtsNodeKind.PathOverride || top.Kind == DtsNodeKind.LabelOverride && !defined.Contains(top.Reference!))
                    _fragments[top] = $"/fragment@{k++}/__overlay__";
                foreach (var n in top.DescendantsAndSelf())
                    foreach (var l in n.Labels) defined.Add(l.Name);
            }
        }
        Walk(plugin, 0);
    }

    /// <summary>The document is an overlay (/plugin/ in it or in an included file).</summary>
    public bool IsPlugin { get; private set; }

    /// <summary>A label by name; a name that is a macro ("&amp;MIPI_I2C_PARENT" with "#define MIPI_I2C_PARENT i2c3") is expanded.</summary>
    public DtsLabelSymbol? FindLabel(string name)
    {
        for (int i = 0; i < 8; i++)
        {
            if (_labels.TryGetValue(name, out var l)) return l;
            if (FindMacro(name) is not { Macro.Parameters: null } m) return null;
            var v = m.Macro.Value.Trim();
            if (v.Length == 0 || !DtsLexer.IsLabelStart(v[0]) || !v.All(DtsLexer.IsLabelChar)) return null;
            name = v;
        }
        return null;
    }

    public DtsMacroSymbol? FindMacro(string name) => _macros.GetValueOrDefault(name);

    /// <summary>The full path of a node (overrides resolved through their labels), or null if unknown.</summary>
    public string? ResolvePath(DtsSourceNode node) => ResolvePath(node, 0);

    private string? ResolvePath(DtsSourceNode node, int depth)
    {
        if (depth > 64) return null;
        if (_fragments.TryGetValue(node, out var fragment)) return fragment;
        switch (node.Kind)
        {
            case DtsNodeKind.Root:
                return "/";
            case DtsNodeKind.PathOverride:
                return node.Reference;
            case DtsNodeKind.LabelOverride:
                return FindLabel(node.Reference!) is { } l ? ResolvePath(l.Definition.Node, depth + 1) : null;
            default:
                string? p;
                if (node.Parent != null) p = ResolvePath(node.Parent, depth + 1);
                else if (_includeContext.TryGetValue(node.Model, out var context)) p = ResolvePath(context, depth + 1);
                else p = "/";
                var name = ExpandUnitAddress(node.Name);
                return p == null ? null : p == "/" ? "/" + name : p + "/" + name;
        }
    }

    /// <summary>"pmic@PMK8350_SID" with "#define PMK8350_SID 0" is "pmic@0" after the preprocessor.</summary>
    private string ExpandUnitAddress(string name)
    {
        int at = name.IndexOf('@');
        if (at < 0) return name;
        var unit = name[(at + 1)..];
        if (unit.Length == 0 || !DtsLexer.IsLabelStart(unit[0]) || FindMacro(unit) is not { Macro.Parameters: null } m) return name;
        var v = m.Macro.Value.Trim();
        return v.Length > 0 && v.All(c => char.IsAsciiHexDigit(c) || c is 'x' or 'X' or ',') ? name[..(at + 1)] + v : name;
    }

    /// <summary>Every node with its full path: the document's and the included files'.</summary>
    public IEnumerable<(string Path, DtsSourceNode Node, string? File)> AllNodePaths()
    {
        foreach (var (file, model) in Files)
            foreach (var n in model.AllNodes)
                if (ResolvePath(n) is { } p) yield return (p, n, file);
        foreach (var n in Document.AllNodes)
            if (ResolvePath(n) is { } p) yield return (p, n, null);
    }

    /// <summary>The definition of a node by its full path: the first statement that defines it.</summary>
    public (DtsSourceNode Node, string? File)? FindNodeByPath(string path)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        foreach (var (p, n, f) in AllNodePaths())
            if (p == path) return (n, f);
        return null;
    }

    /// <summary>The model a file belongs to (null: the document).</summary>
    public DtsSourceModel ModelOf(string? file) => file == null ? Document : Files.FirstOrDefault(f => f.Path == file).Model ?? Document;
}

/// <summary>Known properties, values and keywords for completion and hover help.</summary>
public static class DtsCatalog
{
    public sealed record Entry(string Name, string Description);

    /// <summary>Common device tree properties (devicetree specification and frequent bindings).</summary>
    public static readonly IReadOnlyList<Entry> Properties =
    [
        new("compatible", "Programming model of the device: \"vendor,model\" strings, most specific first"),
        new("model", "Model of the board / device, e.g. \"vendor,board\""),
        new("status", "Operational status: \"okay\", \"disabled\", \"reserved\", \"fail\""),
        new("reg", "Address ranges of the device in its parent's address space (#address-cells, #size-cells)"),
        new("reg-names", "Names of the reg entries"),
        new("#address-cells", "Number of cells of a child's address in reg"),
        new("#size-cells", "Number of cells of a child's size in reg"),
        new("ranges", "Translation between this bus's address space and the parent's; empty for identity"),
        new("dma-ranges", "DMA address translation between this bus and its parent"),
        new("dma-coherent", "The device is DMA coherent"),
        new("device_type", "Legacy device type: \"cpu\", \"memory\", \"pci\""),
        new("phandle", "Unique node identifier (assigned by dtc for referenced nodes)"),
        new("label", "Human readable name of the device"),
        new("interrupts", "Interrupt specifiers (#interrupt-cells of the interrupt parent)"),
        new("interrupt-parent", "Phandle of the interrupt controller"),
        new("interrupts-extended", "<&controller specifier> pairs for interrupts of several controllers"),
        new("interrupt-names", "Names of the interrupts"),
        new("interrupt-controller", "The node is an interrupt controller"),
        new("#interrupt-cells", "Number of cells of an interrupt specifier"),
        new("interrupt-map", "Interrupt routing of a nexus (e.g. a PCI host)"),
        new("interrupt-map-mask", "Mask applied to the unit interrupt specifier for interrupt-map"),
        new("wakeup-source", "The device can wake the system"),
        new("clocks", "Clock specifiers: <&provider index>"),
        new("clock-names", "Names of the clocks"),
        new("#clock-cells", "Number of cells of a clock specifier"),
        new("clock-frequency", "Clock frequency in Hz"),
        new("clock-output-names", "Names of the provided clocks"),
        new("assigned-clocks", "Clocks to configure at probe time"),
        new("assigned-clock-rates", "Rates for assigned-clocks (Hz)"),
        new("assigned-clock-parents", "Parents for assigned-clocks"),
        new("resets", "Reset specifiers: <&provider index>"),
        new("reset-names", "Names of the resets"),
        new("#reset-cells", "Number of cells of a reset specifier"),
        new("power-domains", "Power domain specifiers"),
        new("power-domain-names", "Names of the power domains"),
        new("#power-domain-cells", "Number of cells of a power domain specifier"),
        new("gpios", "GPIO specifiers: <&controller line flags>"),
        new("gpio-controller", "The node is a GPIO controller"),
        new("#gpio-cells", "Number of cells of a GPIO specifier"),
        new("gpio-line-names", "Names of the GPIO lines"),
        new("gpio-ranges", "Mapping of GPIO lines to pin controller pins"),
        new("ngpios", "Number of usable GPIO lines"),
        new("reset-gpios", "GPIO that resets the device"),
        new("enable-gpios", "GPIO that enables the device"),
        new("cd-gpios", "Card detect GPIO"),
        new("wp-gpios", "Write protect GPIO"),
        new("pinctrl-names", "Names of the pin states: \"default\", \"sleep\", ..."),
        new("pinctrl-0", "Pin configuration nodes of the first state"),
        new("pinctrl-1", "Pin configuration nodes of the second state"),
        new("dmas", "DMA specifiers: <&controller channel ...>"),
        new("dma-names", "Names of the DMA channels"),
        new("#dma-cells", "Number of cells of a DMA specifier"),
        new("phys", "PHY specifiers"),
        new("phy-names", "Names of the PHYs"),
        new("#phy-cells", "Number of cells of a PHY specifier"),
        new("iommus", "IOMMU specifiers"),
        new("#iommu-cells", "Number of cells of an IOMMU specifier"),
        new("pwms", "PWM specifiers"),
        new("#pwm-cells", "Number of cells of a PWM specifier"),
        new("mboxes", "Mailbox specifiers"),
        new("#mbox-cells", "Number of cells of a mailbox specifier"),
        new("memory-region", "Phandles of reserved-memory regions"),
        new("no-map", "Reserved memory that must not be mapped by the OS"),
        new("reusable", "Reserved memory the OS may use when the device does not"),
        new("alignment", "Alignment of a dynamically allocated reserved-memory region"),
        new("size", "Size of a dynamically allocated reserved-memory region"),
        new("nvmem-cells", "Phandles of NVMEM cells"),
        new("nvmem-cell-names", "Names of the NVMEM cells"),
        new("operating-points-v2", "Phandle of the OPP table"),
        new("cpu-supply", "Regulator supplying the CPU"),
        new("vdd-supply", "Regulator supplying VDD"),
        new("vcc-supply", "Regulator supplying VCC"),
        new("enable-method", "CPU enable method: \"psci\", \"spin-table\""),
        new("cpu-release-addr", "Release address of a spin-table CPU"),
        new("next-level-cache", "Phandle of the next cache level"),
        new("cache-level", "Cache level"),
        new("cache-unified", "The cache is unified"),
        new("regulator-name", "Name of the regulator output"),
        new("regulator-min-microvolt", "Smallest voltage (µV)"),
        new("regulator-max-microvolt", "Largest voltage (µV)"),
        new("regulator-always-on", "The regulator is never turned off"),
        new("regulator-boot-on", "The regulator is on at boot"),
        new("spi-max-frequency", "Maximum SPI clock (Hz)"),
        new("spi-cpol", "SPI clock polarity 1"),
        new("spi-cpha", "SPI clock phase 1"),
        new("bus-width", "Data bus width (MMC: 1, 4, 8)"),
        new("max-frequency", "Maximum bus frequency (Hz)"),
        new("non-removable", "The device is soldered on (eMMC, SDIO)"),
        new("cap-sd-highspeed", "SD high speed is supported"),
        new("cap-mmc-highspeed", "MMC high speed is supported"),
        new("phy-mode", "Ethernet PHY interface: \"rgmii\", \"rgmii-id\", \"rmii\", ..."),
        new("phy-connection-type", "Same as phy-mode"),
        new("phy-handle", "Phandle of the Ethernet PHY"),
        new("mac-address", "MAC address (6 bytes)"),
        new("local-mac-address", "Default MAC address (6 bytes)"),
        new("dr_mode", "USB role: \"host\", \"peripheral\", \"otg\""),
        new("maximum-speed", "USB speed limit"),
        new("remote-endpoint", "Phandle of the connected OF graph endpoint"),
        new("data-lanes", "Data lanes of a MIPI CSI-2 / DSI link"),
        new("thermal-sensors", "Thermal sensor specifiers"),
        new("#thermal-sensor-cells", "Number of cells of a thermal sensor specifier"),
        new("#cooling-cells", "Number of cells of a cooling device specifier"),
        new("polling-delay", "Thermal polling interval (ms)"),
        new("polling-delay-passive", "Thermal polling interval while cooling (ms)"),
        new("sound-dai", "Digital audio interface specifiers"),
        new("#sound-dai-cells", "Number of cells of a sound DAI specifier"),
        new("bootargs", "Kernel command line (in /chosen)"),
        new("stdout-path", "Console device (in /chosen), e.g. \"serial0:115200n8\""),
        new("linux,initrd-start", "Start of the initrd (in /chosen)"),
        new("linux,initrd-end", "End of the initrd (in /chosen)"),
        new("linux,code", "Input event code (keys)"),
        new("linux,default-trigger", "Default LED trigger"),
        new("default-state", "LED state at boot: \"on\", \"off\", \"keep\""),
        new("firmware-name", "Firmware file name"),
        new("little-endian", "Registers are little endian"),
        new("big-endian", "Registers are big endian"),
        new("msi-parent", "Phandle of the MSI controller"),
        new("bus-range", "PCI bus numbers of the bridge"),
        new("num-lanes", "Number of PCIe lanes"),
        new("target", "Overlay fragment: phandle of the node to change"),
        new("target-path", "Overlay fragment: path of the node to change"),
    ];

    /// <summary>Properties of U-Boot FIT image sources (.its).</summary>
    public static readonly IReadOnlyList<Entry> FitProperties =
    [
        new("description", "Text describing the image, configuration or FIT"),
        new("timestamp", "Creation time (filled in by mkimage)"),
        new("data", "Image data: /incbin/(\"file\")"),
        new("data-size", "Size of external data"),
        new("data-offset", "Offset of external data after the FIT structure"),
        new("data-position", "Absolute position of external data"),
        new("type", "Image type: \"kernel\", \"flat_dt\", \"ramdisk\", \"firmware\", ..."),
        new("arch", "Architecture: \"arm\", \"arm64\", \"riscv\", ..."),
        new("os", "Operating system: \"linux\", \"u-boot\", ..."),
        new("compression", "Compression of the data: \"none\", \"gzip\", \"lzma\", \"lz4\", \"zstd\", \"bzip2\""),
        new("load", "Load address"),
        new("entry", "Entry point"),
        new("algo", "Hash or signature algorithm"),
        new("value", "Hash or signature value (filled in by mkimage)"),
        new("key-name-hint", "Name of the key that signs (its file name without extension)"),
        new("padding", "RSA padding: \"pkcs-1.5\" or \"pss\""),
        new("sign-images", "Images a configuration signature covers (legacy)"),
        new("default", "Default configuration"),
        new("kernel", "Kernel image of the configuration"),
        new("fdt", "Device tree image(s) of the configuration (base first, then overlays)"),
        new("ramdisk", "Ramdisk image of the configuration"),
        new("loadables", "Images loaded by the configuration"),
        new("firmware", "Firmware image of the configuration"),
        new("fpga", "FPGA bitstream of the configuration"),
        new("setup", "x86 setup image"),
        new("script", "Script image"),
        new("tee", "Trusted execution environment image"),
        new("compatible", "Compatible strings of a configuration (selects it by the board's device tree)"),
        new("hashed-nodes", "Nodes covered by a configuration signature (filled in by mkimage)"),
        new("hashed-strings", "Strings block covered by a configuration signature (filled in by mkimage)"),
        new("signer-name", "Signing tool (filled in by mkimage)"),
        new("signer-version", "Version of the signing tool (filled in by mkimage)"),
        new("comment", "Comment of a signature"),
        new("required", "In U-Boot's key node: \"conf\" or \"image\""),
    ];

    /// <summary>Common child node names.</summary>
    public static readonly IReadOnlyList<Entry> Nodes =
    [
        new("cpus", "CPU nodes"),
        new("cpu@0", "A CPU"),
        new("memory@", "Physical memory"),
        new("chosen", "Boot parameters (bootargs, stdout-path)"),
        new("aliases", "Short names of nodes (serial0 = &uart0)"),
        new("reserved-memory", "Memory reserved from normal use"),
        new("soc", "On-chip peripherals"),
        new("__overlay__", "Contents of an overlay fragment"),
        new("ports", "OF graph ports"),
        new("port", "OF graph port"),
        new("endpoint", "OF graph endpoint"),
        new("images", "FIT: the images"),
        new("configurations", "FIT: the configurations"),
        new("hash-1", "FIT: a hash of the image data"),
        new("signature-1", "FIT: a signature"),
    ];

    public static readonly IReadOnlyList<Entry> Keywords =
    [
        new("/dts-v1/;", "Version tag (first line of a source)"),
        new("/plugin/;", "The source is an overlay"),
        new("/include/", "dtc include: /include/ \"file.dtsi\""),
        new("/memreserve/", "Memory reservation: /memreserve/ address size;"),
        new("/delete-node/", "Delete a node: /delete-node/ name; or /delete-node/ &label;"),
        new("/delete-property/", "Delete a property: /delete-property/ name;"),
        new("/omit-if-no-ref/", "Drop the node unless something references it"),
        new("/bits/", "Cell size of an array: /bits/ 8 <...>"),
        new("/incbin/", "File contents: /incbin/(\"file\"[, offset, length])"),
    ];

    public static readonly IReadOnlyList<string> PreprocessorDirectives =
        ["include", "define", "undef", "if", "ifdef", "ifndef", "elif", "else", "endif", "error", "warning"];

    /// <summary>String values of well-known properties.</summary>
    public static IReadOnlyList<Entry> ValuesOf(string property, DtsSourceNode? node)
    {
        static IReadOnlyList<Entry> L(params string[] v) => v.Select(x => new Entry(x, "")).ToList();
        static IReadOnlyList<Entry> T(IEnumerable<UbootTableEntry> t) => t.Select(e => new Entry(e.Name, e.Description)).ToList();
        return property switch
        {
            "status" => L("okay", "disabled", "reserved", "fail", "fail-sss"),
            "device_type" => L("cpu", "memory", "pci", "serial", "network"),
            "dr_mode" => L("host", "peripheral", "otg"),
            "maximum-speed" => L("super-speed-plus", "super-speed", "high-speed", "full-speed", "low-speed"),
            "phy-mode" or "phy-connection-type" => L("rgmii", "rgmii-id", "rgmii-rxid", "rgmii-txid", "rmii", "mii", "gmii", "sgmii", "qsgmii", "usxgmii", "10gbase-r", "2500base-x", "1000base-x", "internal"),
            "enable-method" => L("psci", "spin-table"),
            "method" => L("smc", "hvc"),
            "default-state" => L("on", "off", "keep"),
            "linux,default-trigger" => L("heartbeat", "default-on", "timer", "mmc0", "mmc1", "disk-activity", "cpu", "netdev", "none"),
            "pinctrl-names" => L("default", "sleep", "idle", "init", "state_default"),
            "type" => T(UbootTables.Type),
            "arch" => T(UbootTables.Arch),
            "os" => T(UbootTables.Os),
            "compression" => T(UbootTables.Compression),
            "padding" => L("pkcs-1.5", "pss"),
            "required" => L("conf", "image"),
            "algo" when node?.BaseName.StartsWith("signature", StringComparison.Ordinal) == true =>
                FitSignatureAlgorithm.Hashes.SelectMany(h => FitSignatureAlgorithm.Cryptos.Select(c => new Entry($"{h},{c}", ""))).ToList(),
            "algo" => L([.. UbootTables.HashAlgorithms]),
            _ => [],
        };
    }

    public static string? Describe(string property, bool its)
    {
        var list = its ? FitProperties.Concat(Properties) : Properties.Concat(FitProperties);
        return list.FirstOrDefault(e => e.Name == property)?.Description
               ?? (property.EndsWith("-gpios", StringComparison.Ordinal) ? "GPIO specifiers: <&controller line flags>"
                   : property.EndsWith("-supply", StringComparison.Ordinal) ? "Phandle of the supplying regulator"
                   : property.StartsWith("pinctrl-", StringComparison.Ordinal) ? "Pin configuration nodes of a state"
                   : null);
    }
}

public enum DtsCompletionKind
{
    Label,
    Property,
    Node,
    Value,
    Keyword,
    Directive,
    Macro,
    File,
    Folder,
    Path,
}

/// <summary>A completion: <see cref="InsertText"/> replaces the typed prefix.</summary>
public sealed record DtsCompletionItem(string Text, DtsCompletionKind Kind, string? Detail, string InsertText, int Priority = 0);

/// <summary>Completions for the text from <see cref="Start"/> to the caret.</summary>
public sealed record DtsCompletionResult(int Start, string Prefix, List<DtsCompletionItem> Items);

/// <summary>Code completion, hover help and navigation for DTS sources.</summary>
public static class DtsLanguage
{
    /// <summary>A FIT image source: the file is .its, or it has /images or /configurations.</summary>
    public static bool IsItsSource(DtsSourceModel model, string? path) =>
        path != null && path.EndsWith(".its", StringComparison.OrdinalIgnoreCase)
        || model.AllNodes.Any(n => n.Parent?.Kind == DtsNodeKind.Root && n.Name is "images" or "configurations");

    // ------------------------------------------------------------------ completion

    public static DtsCompletionResult? Complete(DtsSourceModel model, int offset, DtsSymbolIndex? index = null, DtsCompileOptions? options = null, string? path = null)
    {
        var text = model.Text;
        offset = Math.Clamp(offset, 0, text.Length);
        var tok = TypingToken(model, offset);
        if (tok is { Type: DtsTokenType.Comment or DtsTokenType.CharLiteral }) return null;
        if (tok is { Type: DtsTokenType.Directive } dir) return CompleteDirective(model, dir, offset, index, options, path);
        if (tok is { Type: DtsTokenType.String } str) return CompleteString(model, str, offset);
        if (tok is { Type: DtsTokenType.Reference } r && offset > r.Start)
        {
            var refText = text[r.Start..offset];
            if (refText.StartsWith("&{", StringComparison.Ordinal))
                return Result(r.Start + 2, text, offset, NodePaths(model, index));
            return Result(r.Start + 1, text, offset, LabelItems(model, index, withAmpersand: false));
        }

        int start = offset;
        while (start > 0 && DtsLexer.IsNameChar(text[start - 1])) start--;
        // "/del" being typed: a keyword
        if (start > 0 && text[start - 1] == '/' && (start - 1 == 0 || char.IsWhiteSpace(text[start - 2]) || text[start - 2] is ';' or '{' or '}' or ',' or '='))
        {
            bool inValue = model.PropertyAt(start - 1) is { HasValue: true } pv && start - 1 >= pv.ValueStart;
            var kws = DtsCatalog.Keywords
                .Where(k => inValue ? k.Name is "/bits/" or "/incbin/" : k.Name is not ("/bits/" or "/incbin/"))
                .Select(k => new DtsCompletionItem(k.Name, DtsCompletionKind.Keyword, k.Description, k.Name))
                .ToList();
            return new DtsCompletionResult(start - 1, text[(start - 1)..offset], kws);
        }

        bool its = IsItsSource(model, path);
        // "#inc" being typed at the start of a line: a directive (or a property such as #address-cells)
        if (start < offset && text[start] == '#' && LineBlankBefore(text, start))
        {
            var items = DtsCatalog.PreprocessorDirectives.Select(d => new DtsCompletionItem("#" + d, DtsCompletionKind.Directive, null, "#" + d, 1)).ToList();
            if (model.NodeAt(start) is { } n0) items.AddRange(StatementItems(model, n0, index, its).Where(i => i.Text.StartsWith('#')));
            return Result(start, text, offset, items);
        }
        var prop = model.PropertyAt(offset);
        if (prop is { HasValue: true } && offset >= prop.ValueStart && (prop.Semicolon < 0 || offset <= prop.Semicolon))
        {
            if (InCells(model, prop.ValueStart, offset))
            {
                // macros (dt-bindings constants) and &label references
                var items = MacroItems(model, index).Concat(LabelItems(model, index, withAmpersand: true)).ToList();
                return Result(start, text, offset, items);
            }
            // a value that is not started yet (after '=' or ','): offer the known strings with their quotes
            if (PreviousSignificant(model, start) is not ('=' or ',')) return null;
            var values = DtsCatalog.ValuesOf(prop.Name, prop.Node)
                .Select(v => new DtsCompletionItem($"\"{v.Name}\"", DtsCompletionKind.Value, v.Description.Length > 0 ? v.Description : null, $"\"{v.Name}\""))
                .ToList();
            if (its && prop.Name is "kernel" or "fdt" or "ramdisk" or "loadables" or "firmware" or "fpga" or "default")
                values.AddRange(FitNames(model, prop.Name == "default" ? "configurations" : "images").Select(n => new DtsCompletionItem($"\"{n}\"", DtsCompletionKind.Value, null, $"\"{n}\"")));
            return values.Count > 0 ? Result(start, text, offset, values) : null;
        }

        var node = model.NodeAt(offset);
        if (!AtStatementStart(model, start)) return null;
        if (node == null)
        {
            // top level: "/ {", "&label {" and the keywords
            var items = new List<DtsCompletionItem> { new("/ { };", DtsCompletionKind.Node, "The root node", "/ {\n};") };
            items.AddRange(LabelItems(model, index, withAmpersand: true).Select(i => i with { Detail = "Extend " + i.Detail }));
            items.AddRange(DtsCatalog.Keywords.Where(k => k.Name is not ("/bits/" or "/incbin/"))
                .Select(k => new DtsCompletionItem(k.Name, DtsCompletionKind.Keyword, k.Description, k.Name)));
            return Result(start, text, offset, items);
        }
        return Result(start, text, offset, StatementItems(model, node, index, its));
    }

    /// <summary>The token being typed: the one containing the caret or ending at it.</summary>
    private static DtsSourceToken? TypingToken(DtsSourceModel model, int offset)
    {
        var t = model.TokenAt(offset, touching: true);
        if (t is { } tk && tk.Start == offset)
        {
            // the caret is before this token; the previous one may end here
            var prev = model.TokenAt(offset - 1, touching: false);
            t = prev is { } p && p.End == offset ? p : null;
        }
        if (t is { Type: DtsTokenType.String } s && offset == s.End && s.Length >= 2 && model.Text[s.End - 1] == '"') return null; // after the closing quote
        return t;
    }

    private static DtsCompletionResult? Result(int start, string text, int offset, IEnumerable<DtsCompletionItem> items)
    {
        var list = items.GroupBy(i => (i.Text, i.Kind)).Select(g => g.First())
            .OrderByDescending(i => i.Priority).ThenBy(i => i.Text, StringComparer.OrdinalIgnoreCase).ToList();
        return list.Count == 0 ? null : new DtsCompletionResult(start, text[start..offset], list);
    }

    private static bool LineBlankBefore(string text, int i)
    {
        for (int k = i - 1; k >= 0 && text[k] != '\n'; k--)
            if (!char.IsWhiteSpace(text[k])) return false;
        return true;
    }

    private static bool AtStatementStart(DtsSourceModel model, int start)
    {
        // the significant token before the word: '{', ';', '}', a label, /omit-if-no-ref/ or nothing
        int i = start - 1;
        while (true)
        {
            while (i >= 0 && char.IsWhiteSpace(model.Text[i])) i--;
            if (i < 0) return true;
            var t = model.TokenAt(i, touching: false);
            if (t is { Type: DtsTokenType.Comment or DtsTokenType.Directive } c)
            {
                i = c.Start - 1;
                continue;
            }
            if (t is { Type: DtsTokenType.Label }) return true;
            if (t is { Type: DtsTokenType.Keyword } k && model.TokenText(k) == "/omit-if-no-ref/") return true;
            char ch = model.Text[i];
            return ch is '{' or ';' or '}';
        }
    }

    /// <summary>The character before the offset, skipping white space and comments ('\0' at the start).</summary>
    private static char PreviousSignificant(DtsSourceModel model, int offset)
    {
        int i = offset - 1;
        while (true)
        {
            while (i >= 0 && char.IsWhiteSpace(model.Text[i])) i--;
            if (i < 0) return '\0';
            if (model.TokenAt(i, touching: false) is { Type: DtsTokenType.Comment } c)
            {
                i = c.Start - 1;
                continue;
            }
            return model.Text[i];
        }
    }

    private static bool InCells(DtsSourceModel model, int from, int offset)
    {
        int depth = 0;
        foreach (var t in model.Tokens)
        {
            if (t.Start < from) continue;
            if (t.Start >= offset) break;
            if (t.Type != DtsTokenType.Punct || t.Length != 1) continue;
            char c = model.Text[t.Start];
            if (c == '<') depth++;
            else if (c == '>') depth = Math.Max(0, depth - 1);
        }
        return depth > 0;
    }

    private static IEnumerable<string> FitNames(DtsSourceModel model, string section) =>
        model.AllNodes.Where(n => n.Parent?.Name == section && n.Parent.Parent?.Kind == DtsNodeKind.Root).Select(n => n.Name);

    private static IEnumerable<DtsCompletionItem> LabelItems(DtsSourceModel model, DtsSymbolIndex? index, bool withAmpersand)
    {
        IEnumerable<(DtsLabelDefinition Definition, string? File, DtsSymbolIndex? Index)> labels =
            index != null ? index.Labels.Select(l => (l.Definition, l.File, (DtsSymbolIndex?)index))
                          : model.Labels.Select(l => (l, (string?)null, (DtsSymbolIndex?)null));
        foreach (var (def, file, idx) in labels)
        {
            var where = def.Property != null ? $"property {def.Property.Name}" : idx?.ResolvePath(def.Node) ?? def.Node.SourcePath;
            var detail = file != null ? $"{where}  ({Path.GetFileName(file)})" : where;
            var name = withAmpersand ? "&" + def.Name : def.Name;
            yield return new DtsCompletionItem(name, DtsCompletionKind.Label, detail, name, file == null ? 1 : 0);
        }
    }

    private static IEnumerable<DtsCompletionItem> MacroItems(DtsSourceModel model, DtsSymbolIndex? index)
    {
        var macros = index?.Macros ?? model.Macros.Select(m => new DtsMacroSymbol(m, null));
        foreach (var m in macros)
        {
            if (m.Macro.Name.StartsWith("_", StringComparison.Ordinal) && m.Macro.Name.EndsWith("_H", StringComparison.Ordinal)) continue; // include guards
            var detail = m.Macro.Parameters != null ? $"({m.Macro.Parameters}) {m.Macro.Value}" : m.Macro.Value;
            if (m.File != null) detail += $"  ({Path.GetFileName(m.File)})";
            yield return new DtsCompletionItem(m.Macro.Name, DtsCompletionKind.Macro, detail, m.Macro.Name);
        }
    }

    private static IEnumerable<DtsCompletionItem> NodePaths(DtsSourceModel model, DtsSymbolIndex? index)
    {
        var paths = index?.AllNodePaths().Select(p => p.Path) ?? model.AllNodes.Where(n => !n.SourcePath.StartsWith('&')).Select(n => n.SourcePath);
        return paths.Where(p => p != "/").Distinct().Select(p => new DtsCompletionItem(p, DtsCompletionKind.Path, null, p + "}"));
    }

    private static IEnumerable<DtsCompletionItem> StatementItems(DtsSourceModel model, DtsSourceNode node, DtsSymbolIndex? index, bool its)
    {
        // properties used elsewhere in this document and its includes first: they fit its bindings
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in model.AllProperties.Concat(index?.Files.SelectMany(f => f.Model.AllProperties) ?? []))
            used[p.Name] = used.GetValueOrDefault(p.Name) + 1;
        var present = node.Properties.Select(p => p.Name).ToHashSet();
        var catalog = its ? DtsCatalog.FitProperties.Concat(DtsCatalog.Properties) : DtsCatalog.Properties;
        foreach (var e in catalog)
            if (!present.Contains(e.Name))
                yield return new DtsCompletionItem(e.Name, DtsCompletionKind.Property, e.Description, e.Name, used.ContainsKey(e.Name) ? 2 : 0);
        foreach (var (name, count) in used)
            if (!present.Contains(name) && DtsCatalog.Describe(name, its) is var d)
                yield return new DtsCompletionItem(name, DtsCompletionKind.Property, d, name, 1 + Math.Min(count, 50) / 10);
        foreach (var e in DtsCatalog.Nodes)
            yield return new DtsCompletionItem(e.Name, DtsCompletionKind.Node, e.Description, e.Name, -1);
        foreach (var k in DtsCatalog.Keywords.Where(k => k.Name is "/delete-node/" or "/delete-property/" or "/omit-if-no-ref/"))
            yield return new DtsCompletionItem(k.Name, DtsCompletionKind.Keyword, k.Description, k.Name, -2);
    }

    private static DtsCompletionResult? CompleteString(DtsSourceModel model, DtsSourceToken str, int offset)
    {
        var prop = model.PropertyAt(offset);
        if (prop is not { HasValue: true }) return null;
        int start = str.Start + 1;
        var values = DtsCatalog.ValuesOf(prop.Name, prop.Node)
            .Select(v => new DtsCompletionItem(v.Name, DtsCompletionKind.Value, v.Description.Length > 0 ? v.Description : null, v.Name))
            .ToList();
        if (DtsLanguage.IsItsSource(model, null) && prop.Name is "kernel" or "fdt" or "ramdisk" or "loadables" or "firmware" or "fpga" or "default")
            values.AddRange(FitNames(model, prop.Name == "default" ? "configurations" : "images").Select(n => new DtsCompletionItem(n, DtsCompletionKind.Value, null, n)));
        return Result(start, model.Text, offset, values);
    }

    private static DtsCompletionResult? CompleteDirective(DtsSourceModel model, DtsSourceToken dir, int offset, DtsSymbolIndex? index, DtsCompileOptions? options, string? path)
    {
        var text = model.Text;
        var before = text[dir.Start..offset];
        // "#incl" being typed
        int p = 1;
        while (p < before.Length && before[p] is ' ' or '\t') p++;
        int ws = p;
        while (p < before.Length && char.IsAsciiLetter(before[p])) p++;
        if (p == before.Length)
        {
            var items = DtsCatalog.PreprocessorDirectives.Select(d => new DtsCompletionItem(d, DtsCompletionKind.Directive, null, d));
            return Result(dir.Start + ws, text, offset, items);
        }
        var name = before[ws..p];
        if (name is "include" or "include_next")
        {
            var inc = model.IncludeAt(offset);
            if (inc == null || offset < inc.PathSpan.Start) return null;
            var typed = text[inc.PathSpan.Start..offset];
            int slash = typed.LastIndexOf('/');
            var folder = slash >= 0 ? typed[..slash] : "";
            int start = inc.PathSpan.Start + slash + 1;
            return Result(start, text, offset, IncludeFiles(folder, inc.Angle, options, path));
        }
        if (name is "ifdef" or "ifndef" or "if" or "elif" or "undef")
        {
            int start = offset;
            while (start > dir.Start && DtsLexer.IsLabelChar(text[start - 1])) start--;
            return Result(start, text, offset, MacroItems(model, index));
        }
        if (name == "define")
            return null;
        return null;
    }

    private static IEnumerable<DtsCompletionItem> IncludeFiles(string folder, bool angle, DtsCompileOptions? options, string? path)
    {
        var roots = new List<string>();
        if (!angle && path != null && Path.GetDirectoryName(Path.GetFullPath(path)) is { } own) roots.Add(own);
        if (options != null)
        {
            roots.AddRange(options.IncludePaths.Where(d => !string.IsNullOrWhiteSpace(d)));
            if (angle && path != null && Path.GetDirectoryName(Path.GetFullPath(path)) is { } own2) roots.Add(own2);
            if (!string.IsNullOrEmpty(options.BaseDirectory)) roots.Add(options.BaseDirectory);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Distinct())
        {
            string dir;
            try
            {
                dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
            }
            catch (ArgumentException)
            {
                continue;
            }
            IEnumerable<string> dirs, files;
            try
            {
                dirs = Directory.EnumerateDirectories(dir).Take(2000).ToList();
                files = Directory.EnumerateFiles(dir).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".h" or ".dtsi" or ".dts" or ".dtso" or ".its").Take(5000).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var d in dirs)
            {
                var n = Path.GetFileName(d);
                if (seen.Add(n + "/")) yield return new DtsCompletionItem(n + "/", DtsCompletionKind.Folder, null, n + "/", 1);
            }
            foreach (var f in files)
            {
                var n = Path.GetFileName(f);
                if (seen.Add(n)) yield return new DtsCompletionItem(n, DtsCompletionKind.File, null, n);
            }
        }
    }

    // ------------------------------------------------------------------ navigation

    /// <summary>
    /// Where the symbol at the offset is defined: the node of a label reference, the node of a path, a
    /// macro's #define, or an included file.
    /// </summary>
    public static DtsLocation? FindDefinition(DtsSourceModel model, int offset, DtsSymbolIndex? index = null)
    {
        index ??= DtsSymbolIndex.Build(model, null);
        if (model.ReferenceAt(offset) is { } r)
        {
            if (!r.IsPath)
            {
                if (index.FindLabel(r.Target) is not { } l) return null;
                return new DtsLocation(l.File, l.Definition.Span.Start, l.Definition.Span.Length);
            }
            if (index.FindNodeByPath(r.Target) is { } n) return new DtsLocation(n.File, n.Node.NameSpan.Start, n.Node.NameSpan.Length);
            return null;
        }
        if (model.IncludeAt(offset) is { } inc)
            return index.ResolvedIncludes.TryGetValue(inc, out var file) ? new DtsLocation(file, 0, 0) : null;
        // an override "&label {" names its node through the reference; a word may be a macro
        if (WordAt(model.Text, offset) is { } w)
        {
            if (index.FindMacro(w.Word) is { } m) return new DtsLocation(m.File, m.Macro.NameSpan.Start, m.Macro.NameSpan.Length);
            if (index.FindLabel(w.Word) is { } l2 && model.LabelAt(offset) == null)
                return new DtsLocation(l2.File, l2.Definition.Span.Start, l2.Definition.Span.Length);
        }
        return null;
    }

    /// <summary>The label under the caret: a definition "lbl:" or a reference "&amp;lbl".</summary>
    public static string? LabelAt(DtsSourceModel model, int offset)
    {
        if (model.ReferenceAt(offset) is { IsPath: false } r) return r.Target;
        return model.LabelAt(offset)?.Name;
    }

    /// <summary>The definitions and references of a label in the document.</summary>
    public static List<(TextSpan Span, bool IsDefinition)> FindOccurrences(DtsSourceModel model, string label)
    {
        var list = new List<(TextSpan, bool)>();
        foreach (var d in model.Labels.Where(l => l.Name == label)) list.Add((d.Span, true));
        foreach (var r in model.References.Where(r => !r.IsPath && r.Target == label)) list.Add((r.Span, false));
        list.Sort((a, b) => a.Item1.Start.CompareTo(b.Item1.Start));
        return list;
    }

    /// <summary>The word (macro, label or name) at the offset.</summary>
    public static (string Word, TextSpan Span)? WordAt(string text, int offset)
    {
        if (offset < 0 || offset > text.Length) return null;
        int s = offset, e = offset;
        while (s > 0 && DtsLexer.IsNameChar(text[s - 1])) s--;
        while (e < text.Length && DtsLexer.IsNameChar(text[e])) e++;
        return e > s ? (text[s..e], new TextSpan(s, e - s)) : null;
    }

    // ------------------------------------------------------------------ hover

    /// <summary>Help text for the symbol at the offset, or null.</summary>
    public static string? Hover(DtsSourceModel model, int offset, DtsSymbolIndex? index = null, string? path = null)
    {
        index ??= DtsSymbolIndex.Build(model, null);
        var tok = model.TokenAt(offset, touching: false);
        if (tok is { Type: DtsTokenType.Comment }) return null;
        if (model.ReferenceAt(offset) is { } r)
        {
            if (r.IsPath)
                return index.FindNodeByPath(r.Target) is { } pn ? NodeSummary(r.Target, pn.Node, pn.File, index) : $"&{{{r.Target}}}: no such node";
            if (index.FindLabel(r.Target) is not { } l) return $"&{r.Target}: undefined label";
            var nodePath = index.ResolvePath(l.Definition.Node) ?? l.Definition.Node.SourcePath;
            if (l.Definition.Property != null)
                return $"&{r.Target} → property {l.Definition.Property.Name} of {nodePath}{Where(l.File, l.Model, l.Definition.Span.Start)}";
            return $"&{r.Target} → " + NodeSummary(nodePath, l.Definition.Node, l.File, index);
        }
        if (model.LabelAt(offset) is { } def)
        {
            int refs = model.References.Count(x => !x.IsPath && x.Target == def.Name);
            var where = def.Property != null ? $"property {def.Property.Name}" : index.ResolvePath(def.Node) ?? def.Node.SourcePath;
            return $"label {def.Name}: {where}\n{refs} reference(s) in this file";
        }
        if (model.IncludeAt(offset) is { } inc)
            return index.ResolvedIncludes.TryGetValue(inc, out var f) ? f : $"{inc.Path}: not found in the include paths";
        if (tok is { Type: DtsTokenType.Word } w)
        {
            var word = model.TokenText(w);
            var prop = model.PropertyAt(offset);
            if (prop != null && prop.NameSpan.Contains(offset))
            {
                var its = IsItsSource(model, path);
                return DtsCatalog.Describe(prop.Name, its) is { } d ? $"{prop.Name}: {d}" : null;
            }
            if (index.FindMacro(word) is { } m)
            {
                var sig = m.Macro.Parameters != null ? $"#define {m.Macro.Name}({m.Macro.Parameters}) {m.Macro.Value}" : $"#define {m.Macro.Name} {m.Macro.Value}";
                return m.File != null ? $"{sig}\n{m.File}" : sig;
            }
            if (model.EnclosingNode(offset) is { } node && node.NameSpan.Contains(offset) && node.Kind == DtsNodeKind.Node)
            {
                var full = index.ResolvePath(node);
                var labels = string.Join(", ", node.Labels.Select(l => l.Name));
                return full == null ? null : labels.Length > 0 ? $"{full}\nlabels: {labels}" : full;
            }
        }
        return null;
    }

    private static string Where(string? file, DtsSourceModel model, int offset)
    {
        var (line, _) = model.LineColumn(offset);
        return file == null ? $"\nline {line}" : $"\n{Path.GetFileName(file)}:{line}";
    }

    private static string NodeSummary(string path, DtsSourceNode node, string? file, DtsSymbolIndex index)
    {
        var model = index.ModelOf(file);
        var sb = new StringBuilder(path);
        sb.Append(Where(file, model, node.NameSpan.Start));
        foreach (var p in node.Properties.Take(6))
        {
            var stmt = model.Text[p.NameSpan.Start..Math.Max(p.NameSpan.End, Math.Min(p.End, model.Text.Length))];
            stmt = string.Join(' ', stmt.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
            if (stmt.Length > 90) stmt = stmt[..87] + "…";
            sb.Append("\n  ").Append(stmt);
        }
        if (node.Properties.Count > 6) sb.Append("\n  …");
        return sb.ToString();
    }
}
