using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Dts;

/// <summary>Options for <see cref="DtsDecompiler"/>.</summary>
public sealed class DtsDecompileOptions
{
    /// <summary>Restore node labels from the __symbols__ node (if present).</summary>
    public bool LabelsFromSymbols { get; set; } = true;

    /// <summary>Replace phandle cells of well-known properties by &amp;label references.</summary>
    public bool ResolvePhandles { get; set; } = true;

    /// <summary>Write labels stored in the tree (e.g. after compiling).</summary>
    public bool WriteTreeLabels { get; set; } = true;

    /// <summary>Byte strings are wrapped after this many bytes per line (0 = never).</summary>
    public int BytesPerLine { get; set; } = 16;

    /// <summary>
    /// Called for properties whose value exceeds <see cref="ExternalThreshold"/>. Return a file name
    /// to emit <c>/incbin/("name")</c>, or null to inline the value.
    /// </summary>
    public Func<FdtNode, FdtProperty, string?>? ExternalBlobWriter { get; set; }

    public int ExternalThreshold { get; set; } = 4096;

    /// <summary>
    /// Properties above this size are summarized instead of written (0 = always write). The summary
    /// (<see cref="DtsDecompiler.OmittedMarker"/>) is a compile error, so such text is a preview only.
    /// </summary>
    public int MaxInlineBytes { get; set; }

    /// <summary>Optional filter: return false to skip a property.</summary>
    public Func<FdtNode, FdtProperty, bool>? PropertyFilter { get; set; }

    /// <summary>Optional header comment lines.</summary>
    public List<string> HeaderComments { get; set; } = [];
}

/// <summary>Converts a device tree (DTB) back to DTS source text.</summary>
public static class DtsDecompiler
{
    private static readonly HashSet<string> PhandleProps = new(StringComparer.Ordinal)
    {
        "interrupt-parent", "phy-handle", "phy", "cpu", "remote-endpoint", "memory-region",
        "next-level-cache", "power-domains-parent", "operating-points-v2", "msi-parent",
        "iommu-map-parent", "ti,syscon", "syscon", "sram", "ethernet", "pinctrl-0", "pinctrl-1",
        "pinctrl-2", "pinctrl-3", "trip", "cooling-device-parent",
    };

    /// <summary>Written instead of a value left out by <see cref="DtsDecompileOptions.MaxInlineBytes"/>.</summary>
    public const string OmittedMarker = "/omitted/";

    public static string Decompile(byte[] dtb, DtsDecompileOptions? options = null) =>
        Decompile(FdtBlob.Read(dtb), options);

    public static string Decompile(FdtTree tree, DtsDecompileOptions? options = null)
    {
        options ??= new DtsDecompileOptions();
        var sb = new StringBuilder();
        foreach (var c in options.HeaderComments) sb.Append("// ").Append(c).Append('\n');
        if (options.HeaderComments.Count > 0) sb.Append('\n');
        sb.Append("/dts-v1/;\n");

        bool plugin = tree.Root.GetChild("__fixups__") != null || tree.Root.GetChild("__local_fixups__") != null;
        if (plugin) sb.Append("/plugin/;\n");
        sb.Append('\n');

        foreach (var r in tree.ReserveMap)
            sb.Append($"/memreserve/\t0x{r.Address:x16} 0x{r.Size:x16};\n");

        // labels
        var labels = new Dictionary<FdtNode, List<string>>();
        if (options.WriteTreeLabels)
            foreach (var n in tree.Root.DescendantsAndSelf())
                if (n.Labels.Count > 0) labels[n] = [.. n.Labels];
        if (options.LabelsFromSymbols && tree.Root.GetChild("__symbols__") is { } sym)
        {
            foreach (var p in sym.Properties)
            {
                // a name that is not a DTS label (written by another tool) would make the source uncompilable;
                // the __symbols__ property itself is still written below
                if (!IsValidLabel(p.Name)) continue;
                var path = p.AsString();
                var target = tree.Root.FindNode(path);
                if (target == null) continue;
                if (!labels.TryGetValue(target, out var list)) labels[target] = list = [];
                if (!list.Contains(p.Name)) list.Add(p.Name);
            }
        }

        // phandle -> label map for reference reconstruction.
        // Not for overlays: their __local_fixups__ / __fixups__ are written out as they are, and the
        // compiler would add a second fixup entry for every reconstructed &label reference.
        var phandleLabels = new Dictionary<uint, string>();
        if (options.ResolvePhandles && !plugin)
        {
            foreach (var n in tree.Root.DescendantsAndSelf())
            {
                var ph = n.GetU32("phandle") ?? n.GetU32("linux,phandle");
                if (ph is { } v && labels.TryGetValue(n, out var l) && l.Count > 0)
                    phandleLabels[v] = l[0];
            }
        }

        var ctx = new Ctx(options, labels, phandleLabels);
        WriteNode(sb, tree.Root, 0, ctx);
        return sb.ToString();
    }

    private sealed record Ctx(DtsDecompileOptions Options, Dictionary<FdtNode, List<string>> Labels, Dictionary<uint, string> PhandleLabels);

    private static void Indent(StringBuilder sb, int level) => sb.Append('\t', level);

    private static void WriteNode(StringBuilder sb, FdtNode node, int level, Ctx ctx)
    {
        Indent(sb, level);
        if (ctx.Labels.TryGetValue(node, out var ls))
            foreach (var l in ls) sb.Append(l).Append(": ");
        sb.Append(node.IsRoot ? "/" : node.Name).Append(" {\n");
        foreach (var p in node.Properties)
        {
            if (ctx.Options.PropertyFilter != null && !ctx.Options.PropertyFilter(node, p)) continue;
            Indent(sb, level + 1);
            foreach (var l in p.Labels) sb.Append(l).Append(": ");
            sb.Append(p.Name);
            if (p.Value.Length == 0)
            {
                sb.Append(";\n");
                continue;
            }
            sb.Append(" = ");
            WriteValue(sb, node, p, level + 1, ctx);
            sb.Append(";\n");
        }
        foreach (var c in node.Children)
        {
            sb.Append('\n');
            WriteNode(sb, c, level + 1, ctx);
        }
        Indent(sb, level);
        sb.Append("};\n");
    }

    private static void WriteValue(StringBuilder sb, FdtNode node, FdtProperty p, int level, Ctx ctx)
    {
        var v = p.Value;
        if (ctx.Options.ExternalBlobWriter != null && v.Length > ctx.Options.ExternalThreshold)
        {
            var file = ctx.Options.ExternalBlobWriter(node, p);
            if (file != null)
            {
                sb.Append("/incbin/(\"").Append(EscapeString(file)).Append("\")");
                return;
            }
        }
        if (ctx.Options.MaxInlineBytes > 0 && v.Length > ctx.Options.MaxInlineBytes)
        {
            // must not compile to an empty value: the compiler rejects this marker with an explanation
            sb.Append($"{OmittedMarker} /* {v.Length} bytes */");
            return;
        }

        if (IsPrintableStringList(v))
        {
            var parts = new FdtProperty(p.Name, v).AsStringList();
            sb.Append(string.Join(", ", parts.Select(s => "\"" + EscapeString(s) + "\"")));
            return;
        }

        if (v.Length % 4 == 0)
        {
            bool refProp = ctx.Options.ResolvePhandles && ctx.PhandleLabels.Count > 0 &&
                           (PhandleProps.Contains(p.Name) || p.Name.EndsWith("-parent") || p.Name.EndsWith("-handle"));
            sb.Append('<');
            int n = v.Length / 4;
            for (int i = 0; i < n; i++)
            {
                if (i > 0)
                {
                    if (i % 16 == 0)
                    {
                        sb.Append('\n');
                        Indent(sb, level + 1);
                    }
                    else sb.Append(' ');
                }
                uint cell = BigEndian.ReadU32(v, i * 4);
                if (refProp && ctx.PhandleLabels.TryGetValue(cell, out var lbl) && (n == 1 || p.Name.StartsWith("pinctrl-")))
                    sb.Append('&').Append(lbl);
                else
                    sb.Append("0x").Append(cell.ToString("x2"));
            }
            sb.Append('>');
            return;
        }

        sb.Append('[');
        int per = ctx.Options.BytesPerLine;
        for (int i = 0; i < v.Length; i++)
        {
            if (i > 0)
            {
                if (per > 0 && i % per == 0)
                {
                    sb.Append('\n');
                    Indent(sb, level + 1);
                }
                else sb.Append(' ');
            }
            sb.Append(v[i].ToString("x2"));
        }
        sb.Append(']');
    }

    /// <summary>Same heuristic as dtc's util_is_printable_string.</summary>
    public static bool IsPrintableStringList(ReadOnlySpan<byte> v)
    {
        if (v.Length == 0 || v[^1] != 0) return false;
        int i = 0;
        while (i < v.Length)
        {
            int start = i;
            while (i < v.Length && v[i] != 0 && IsPrint(v[i])) i++;
            if (i >= v.Length || v[i] != 0 || i == start) return false;
            i++;
        }
        return true;
    }

    private static bool IsPrint(byte b) => b >= 0x20 && b < 0x7f;

    private static bool IsValidLabel(string s) =>
        s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_') && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static string EscapeString(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20) sb.Append($"\\x{(int)c:x2}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Formats a single property value as DTS text (used by the property editor).</summary>
    public static string FormatValue(FdtProperty p, int maxBytes = 0)
    {
        if (p.Value.Length == 0) return "";
        var sb = new StringBuilder();
        var ctx = new Ctx(new DtsDecompileOptions { BytesPerLine = 0, MaxInlineBytes = maxBytes, ResolvePhandles = false }, [], []);
        WriteValue(sb, new FdtNode("x"), p, 0, ctx);
        return sb.ToString().Replace("\n", " ").Replace("\t", "");
    }

    /// <summary>Short human-readable type guess for UI display.</summary>
    public static string GuessType(FdtProperty p)
    {
        var v = p.Value;
        if (v.Length == 0) return "empty";
        if (IsPrintableStringList(v)) return v.Count(b => b == 0) > 1 ? "string-list" : "string";
        if (v.Length % 4 == 0) return v.Length == 4 ? "u32" : v.Length == 8 ? "u64/cells" : "cells";
        return "bytes";
    }
}
