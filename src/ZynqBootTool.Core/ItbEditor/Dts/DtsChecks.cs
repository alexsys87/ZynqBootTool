// SPDX-License-Identifier: GPL-2.0-or-later
// A C# port of checks.c from dtc 1.7.0 (https://git.kernel.org/pub/scm/utils/dtc/dtc.git),
// (C) Copyright David Gibson <dwg@au1.ibm.com>, IBM Corporation. 2007, and the dtc contributors.
// As a translation of that file it is covered by the GNU General Public License, version 2 or later.

using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Dts;

/// <summary>A finding of the device tree checks: the check name as dtc calls it, the node and property it concerns.</summary>
public sealed record DtsCheckMessage(string Check, DtsSeverity Severity, string? NodePath, string? Property, string Text)
{
    /// <summary>"/path:prop: text", as dtc prints it after the check name.</summary>
    public string Message => NodePath == null ? Text : Property == null ? $"{NodePath}: {Text}" : $"{NodePath}:{Property}: {Text}";

    public override string ToString() => $"{(Severity == DtsSeverity.Error ? "ERROR" : "Warning")} ({Check}): {Message}";
}

/// <summary>Which checks run, like dtc's -W / -E options.</summary>
public sealed class DtsCheckOptions
{
    /// <summary>Checks to turn on as warnings (dtc -W name), including the ones that are off by default.</summary>
    public HashSet<string> Enable { get; } = [];

    /// <summary>Checks to turn off (dtc -W no-name); the checks that depend on them go off too.</summary>
    public HashSet<string> Disable { get; } = [];

    /// <summary>Checks whose findings are errors (dtc -E name).</summary>
    public HashSet<string> Errors { get; } = [];
}

/// <summary>
/// Semantic checks of a device tree: a port of dtc 1.7.0's checks.c with the same check names, order,
/// prerequisites, messages and quirks (reg / ranges against #address-cells and #size-cells, unit addresses,
/// simple-bus / PCI / I2C / SPI buses, phandle arguments of clocks, gpios, interrupts and other providers,
/// interrupt-map, aliases, /chosen, OF graph ports and endpoints, ...).
/// </summary>
public static class DtsChecks
{
    /// <summary>Names of all checks, in dtc's order.</summary>
    public static IReadOnlyList<string> Names => Table(new Runner(new CheckNode { Name = "" }, false)).Select(c => c.Name).ToList();

    /// <summary>Checks that are off unless enabled (dtc defines them with CHECK).</summary>
    public static IReadOnlyList<string> OffByDefault => Table(new Runner(new CheckNode { Name = "" }, false))
        .Where(c => !c.Warn && !c.Error).Select(c => c.Name).ToList();

    /// <summary>
    /// Checks a device tree read from a blob (no source types or references, like "dtc -I dtb"). For an
    /// overlay, <paramref name="isPlugin"/> makes unresolved (0xffffffff) phandles be skipped as dtc does
    /// for /plugin/ sources.
    /// </summary>
    public static List<DtsCheckMessage> Run(FdtTree tree, DtsCheckOptions? options = null, bool isPlugin = false)
    {
        var root = CheckNode.FromFdt(tree.Root, null);
        return Run(root, isPlugin, options).Select(f => f.Message).ToList();
    }

    internal sealed record Finding(DtsCheckMessage Message, CheckNode? Node, CheckProp? Prop);

    internal static List<Finding> Run(CheckNode root, bool isPlugin, DtsCheckOptions? options)
    {
        var runner = new Runner(root, isPlugin);
        var table = Table(runner);
        options ??= new DtsCheckOptions();
        foreach (var name in options.Enable.Concat(options.Disable).Concat(options.Errors))
            if (table.All(c => c.Name != name)) throw new ArgumentException($"Unknown check name \"{name}\"");
        foreach (var name in options.Enable) EnableWarnError(table.First(c => c.Name == name), true, false);
        foreach (var name in options.Errors) EnableWarnError(table.First(c => c.Name == name), false, true);
        foreach (var name in options.Disable) DisableWarnError(table, table.First(c => c.Name == name), true, true);
        root.FillPaths("");
        // dtc: "error = error || run_check(c)" - after a failed error check the remaining checks do not run
        bool error = false;
        foreach (var c in table)
            if (c.Warn || c.Error) error = error || runner.RunCheck(c);
        return runner.Findings;
    }

    private static void EnableWarnError(Check c, bool warn, bool error)
    {
        if ((warn && !c.Warn) || (error && !c.Error))
            foreach (var p in c.Prereqs) EnableWarnError(p, warn, error);
        c.Warn |= warn;
        c.Error |= error;
    }

    private static void DisableWarnError(List<Check> table, Check c, bool warn, bool error)
    {
        if ((warn && c.Warn) || (error && c.Error))
            foreach (var cc in table)
                if (cc.Prereqs.Contains(c)) DisableWarnError(table, cc, warn, error);
        c.Warn &= !warn;
        c.Error &= !error;
    }

    // ------------------------------------------------------------------ model

    /// <summary>A node as the checks see it (live nodes and properties only).</summary>
    internal sealed class CheckNode
    {
        public required string Name;
        public CheckNode? Parent;
        public List<CheckProp> Props = [];
        public List<CheckNode> Children = [];

        /// <summary>dtc's node->children: also true when every child was deleted.</summary>
        public bool AnyChildren;

        /// <summary>Name of the first child, deleted ones included (dtc's node->children->name).</summary>
        public string? FirstChildName;

        public object? Source;
        public string FullPath = "/";

        // set while checking (dtc keeps them in struct node, zeroed on allocation)
        public int AddrCells;
        public int SizeCells;
        public string? Bus;
        public uint Phandle;

        public int BaseNameLength => Name.IndexOf('@') is var i and >= 0 ? i : Name.Length;
        public string BaseName => Name[..BaseNameLength];
        public string UnitName => BaseNameLength < Name.Length ? Name[(BaseNameLength + 1)..] : "";

        public CheckProp? Prop(string name) => Props.Find(p => p.Name == name);

        public void FillPaths(string prefix)
        {
            FullPath = Parent == null ? "/" : prefix + "/" + Name;
            foreach (var c in Children) c.FillPaths(Parent == null ? "" : FullPath);
        }

        public static CheckNode FromFdt(FdtNode n, CheckNode? parent)
        {
            var c = new CheckNode { Name = n.Name, Parent = parent, Source = n, AnyChildren = n.Children.Count > 0, FirstChildName = n.Children.FirstOrDefault()?.Name };
            foreach (var p in n.Properties) c.Props.Add(new CheckProp { Name = p.Name, Value = p.Value, Source = p });
            foreach (var ch in n.Children) c.Children.Add(FromFdt(ch, c));
            return c;
        }
    }

    internal sealed class CheckProp
    {
        public required string Name;
        public required byte[] Value;

        /// <summary>Byte offsets of phandle references (&amp;label) in the value.</summary>
        public HashSet<int>? PhandleRefs;

        /// <summary>The value came from source and carries dtc's type markers (so PhandleRefs is meaningful).</summary>
        public bool HasMarkers;

        public object? Source;

        public int Length => Value.Length;

        public uint Cell(int n) => (n + 1) * 4 <= Value.Length ? BigEndian.ReadU32(Value, n * 4) : 0;

        /// <summary>propval_cell(): dtc asserts a single cell; the first cell (or 0) is used here.</summary>
        public uint Cell() => Cell(0);

        /// <summary>The value as a C string (up to the first NUL).</summary>
        public string CString
        {
            get
            {
                int end = Array.IndexOf(Value, (byte)0);
                return Encoding.Latin1.GetString(Value, 0, end < 0 ? Value.Length : end);
            }
        }
    }

    private enum Status
    {
        Unchecked,
        Prereq,
        Passed,
        Failed,
    }

    private sealed class Check(string name, Action<Check, CheckNode>? fn, bool warn, bool error, params Check[] prereqs)
    {
        public readonly string Name = name;
        public readonly Action<Check, CheckNode>? Fn = fn;
        public bool Warn = warn;
        public bool Error = error;
        public readonly Check[] Prereqs = prereqs;
        public Status Status;
        public bool InProgress;
        public string? Data;
    }

    private sealed class Provider(string propName, string cellName, bool optional = false)
    {
        public readonly string PropName = propName;
        public readonly string CellName = cellName;
        public readonly bool Optional = optional;
    }

    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Digits = "0123456789";
    private const string NodeChars = Lower + Upper + Digits + ",._+-@";
    private const string PropChars = Lower + Upper + Digits + ",._+*#?-";
    private const string StrictChars = Lower + Upper + Digits + ",-";

    private const string PciBus = "PCI";
    private const string SimpleBus = "simple-bus";
    private const string I2cBus = "i2c-bus";
    private const string SpiBus = "spi-bus";
    private const string GraphPortBus = "graph-port";
    private const string GraphPortsBus = "graph-ports";

    // ------------------------------------------------------------------ runner

    private sealed class Runner(CheckNode root, bool isPlugin)
    {
        public readonly CheckNode Root = root;
        public readonly bool IsPlugin = isPlugin;
        public readonly List<Finding> Findings = [];

        /// <summary>run_check(): prerequisites first; a check whose prerequisite did not pass does not run.</summary>
        public bool RunCheck(Check c)
        {
            bool error = false;
            if (c.Status == Status.Unchecked)
            {
                c.InProgress = true;
                foreach (var prq in c.Prereqs)
                {
                    // as in dtc, a failed error check leaves the remaining prerequisites unchecked
                    error = error || RunCheck(prq);
                    if (prq.Status != Status.Passed)
                    {
                        c.Status = Status.Prereq;
                        Msg(c, null, null, $"Failed prerequisite '{prq.Name}'");
                    }
                }
                if (c.Status == Status.Unchecked)
                {
                    Walk(c, Root);
                    if (c.Status == Status.Unchecked) c.Status = Status.Passed;
                }
                c.InProgress = false;
            }
            if (c.Status != Status.Passed && c.Error) error = true;
            return error;
        }

        private void Walk(Check c, CheckNode node)
        {
            c.Fn?.Invoke(c, node);
            foreach (var child in node.Children) Walk(c, child);
        }

        private void Msg(Check c, CheckNode? node, CheckProp? prop, string text)
        {
            if (!c.Warn && !c.Error) return;
            var sev = c.Error ? DtsSeverity.Error : DtsSeverity.Warning;
            Findings.Add(new Finding(new DtsCheckMessage(c.Name, sev, node?.FullPath, prop?.Name, text), node, prop));
        }

        public void Fail(Check c, CheckNode node, string text)
        {
            c.Status = Status.Failed;
            Msg(c, node, null, text);
        }

        public void FailProp(Check c, CheckNode node, CheckProp? prop, string text)
        {
            c.Status = Status.Failed;
            Msg(c, node, prop, text);
        }

        // ---- helpers

        public static int NodeAddrCells(CheckNode n) => n.AddrCells == -1 ? 2 : n.AddrCells;

        public static int NodeSizeCells(CheckNode n) => n.SizeCells == -1 ? 1 : n.SizeCells;

        public static bool PhandleIsValid(uint p) => p != 0 && p != 0xffffffff;

        private Dictionary<uint, CheckNode>? _phandles;

        /// <summary>get_node_by_phandle(): the first node in tree order with that phandle.</summary>
        public CheckNode? NodeByPhandle(CheckNode tree, uint phandle)
        {
            if (!PhandleIsValid(phandle)) return null;
            if (_phandles == null)
            {
                _phandles = [];
                void Index(CheckNode n)
                {
                    if (PhandleIsValid(n.Phandle)) _phandles.TryAdd(n.Phandle, n);
                    foreach (var c in n.Children) Index(c);
                }
                Index(Root);
            }
            return _phandles.GetValueOrDefault(phandle);
        }

        /// <summary>explicit_phandles gave the node its phandle; nodes get them in tree order, so the first stays.</summary>
        public void PhandleSet(CheckNode node) => _phandles?.TryAdd(node.Phandle, node);

        /// <summary>get_node_by_path(): components match whole node names; an empty rest is the node itself.</summary>
        public static CheckNode? NodeByPath(CheckNode tree, string path)
        {
            if (path.Length == 0) return tree;
            int i = 0;
            while (i < path.Length && path[i] == '/') i++;
            path = path[i..];
            int slash = path.IndexOf('/');
            foreach (var child in tree.Children)
            {
                if (slash >= 0 && path[..slash] == child.Name) return NodeByPath(child, path[(slash + 1)..]);
                if (slash < 0 && path == child.Name) return child;
            }
            return null;
        }

        public static bool IsOneString(byte[] v)
        {
            if (v.Length == 0) return false;
            for (int i = 0; i < v.Length - 1; i++)
                if (v[i] == 0) return false;
            return v[^1] == 0;
        }

        public static int Strspn(string s, string accept)
        {
            int n = 0;
            while (n < s.Length && accept.Contains(s[n])) n++;
            return n;
        }

        public static bool IsCompatible(CheckNode node, string compat)
        {
            var p = node.Prop("compatible");
            if (p == null) return false;
            int i = 0;
            while (i < p.Length)
            {
                int end = Array.IndexOf(p.Value, (byte)0, i);
                if (end < 0) end = p.Length;
                if (Encoding.Latin1.GetString(p.Value, i, end - i) == compat) return true;
                i = end + 1;
            }
            return false;
        }

        public static bool IsInterruptProvider(CheckNode n) => n.Prop("interrupt-controller") != null || n.Prop("interrupt-map") != null;

        public static bool IsDisabled(CheckNode n) => n.Prop("status") is { } p && p.CString == "disabled";

        public static string Hex(ulong v) => v.ToString("x");
    }

    // ------------------------------------------------------------------ the checks (dtc checks.c)

    private static List<Check> Table(Runner r)
    {
        // utility checks
        void IsString(Check c, CheckNode node)
        {
            var prop = node.Prop(c.Data!);
            if (prop == null) return;
            if (!Runner.IsOneString(prop.Value)) r.FailProp(c, node, prop, "property is not a string");
        }

        void IsStringList(Check c, CheckNode node)
        {
            var prop = node.Prop(c.Data!);
            if (prop == null) return;
            int rem = prop.Length, at = 0;
            while (rem > 0)
            {
                int l = 0;
                while (l < rem && prop.Value[at + l] != 0) l++;
                if (l == rem)
                {
                    r.FailProp(c, node, prop, "property is not a string list");
                    break;
                }
                rem -= l + 1;
                at += l + 1;
            }
        }

        void IsCell(Check c, CheckNode node)
        {
            var prop = node.Prop(c.Data!);
            if (prop == null) return;
            if (prop.Length != 4) r.FailProp(c, node, prop, "property is not a single cell");
        }

        Check Warning(string name, Action<Check, CheckNode>? fn, params Check[] pre) => new(name, fn, true, false, pre);
        Check Error(string name, Action<Check, CheckNode>? fn, params Check[] pre) => new(name, fn, false, true, pre);
        Check Off(string name, Action<Check, CheckNode>? fn, params Check[] pre) => new(name, fn, false, false, pre);
        Check With(Check c, string data)
        {
            c.Data = data;
            return c;
        }

        var alwaysFail = Off("always_fail", (c, n) => r.Fail(c, n, "always_fail check"));

        // structural checks
        var duplicateNodeNames = Error("duplicate_node_names", (c, node) =>
        {
            for (int i = 0; i < node.Children.Count; i++)
                for (int j = i + 1; j < node.Children.Count; j++)
                    if (node.Children[i].Name == node.Children[j].Name) r.Fail(c, node.Children[j], "Duplicate node name");
        });
        var duplicatePropertyNames = Error("duplicate_property_names", (c, node) =>
        {
            for (int i = 0; i < node.Props.Count; i++)
                for (int j = i + 1; j < node.Props.Count; j++)
                    if (node.Props[i].Name == node.Props[j].Name) r.FailProp(c, node, node.Props[i], "Duplicate property name");
        });
        var nodeNameChars = Error("node_name_chars", (c, node) =>
        {
            int n = Runner.Strspn(node.Name, NodeChars);
            if (n < node.Name.Length) r.Fail(c, node, $"Bad character '{node.Name[n]}' in node name");
        });
        var nodeNameCharsStrict = Off("node_name_chars_strict", (c, node) =>
        {
            int n = Runner.Strspn(node.Name, StrictChars);
            if (n < node.BaseNameLength) r.Fail(c, node, $"Character '{node.Name[n]}' not recommended in node name");
        });
        var nodeNameFormat = Error("node_name_format", (c, node) =>
        {
            if (node.UnitName.Contains('@')) r.Fail(c, node, "multiple '@' characters in node name");
        }, nodeNameChars);
        var nodeNameVsPropertyName = Warning("node_name_vs_property_name", (c, node) =>
        {
            if (node.Parent == null) return;
            if (node.Parent.Prop(node.Name) != null) r.Fail(c, node, "node name and property name conflict");
        }, nodeNameChars);
        var unitAddressVsReg = Warning("unit_address_vs_reg", (c, node) =>
        {
            var unit = node.UnitName;
            var prop = node.Prop("reg");
            if (node.Children.Any(ch => ch.Name == "__overlay__")) return;
            if (prop == null)
            {
                prop = node.Prop("ranges");
                if (prop is { Length: 0 }) prop = null;
            }
            if (prop != null)
            {
                if (unit.Length == 0) r.Fail(c, node, "node has a reg or ranges property, but no unit name");
            }
            else if (unit.Length > 0)
            {
                r.Fail(c, node, "node has a unit name, but no reg or ranges property");
            }
        });
        var propertyNameChars = Error("property_name_chars", (c, node) =>
        {
            foreach (var prop in node.Props)
            {
                int n = Runner.Strspn(prop.Name, PropChars);
                if (n < prop.Name.Length) r.FailProp(c, node, prop, $"Bad character '{prop.Name[n]}' in property name");
            }
        });
        var propertyNameCharsStrict = Off("property_name_chars_strict", (c, node) =>
        {
            foreach (var prop in node.Props)
            {
                var name = prop.Name;
                int n = Runner.Strspn(name, StrictChars);
                if (n == name.Length || name == "device_type") continue;
                // '#' is only allowed at the start of the name, not counting the vendor prefix
                if (name[n] == '#' && (n == 0 || name[n - 1] == ','))
                {
                    name = name[(n + 1)..];
                    n = Runner.Strspn(name, StrictChars);
                }
                if (n < name.Length) r.FailProp(c, node, prop, $"Character '{name[n]}' not recommended in property name");
            }
        });

        // labels and references are checked by the compiler
        var duplicateLabel = Error("duplicate_label", null);

        uint CheckPhandleProp(Check c, CheckNode node, string propName)
        {
            var prop = node.Prop(propName);
            if (prop == null) return 0;
            if (prop.Length != 4)
            {
                r.FailProp(c, node, prop, $"bad length ({prop.Length}) {prop.Name} property");
                return 0;
            }
            // a reference in "phandle" is filled in by the compiler
            if (prop.PhandleRefs is { Count: > 0 }) return 0;
            uint phandle = prop.Cell();
            if (!Runner.PhandleIsValid(phandle))
            {
                r.FailProp(c, node, prop, $"bad value (0x{phandle:x}) in {prop.Name} property");
                return 0;
            }
            return phandle;
        }

        var explicitPhandles = Error("explicit_phandles", (c, node) =>
        {
            uint phandle = CheckPhandleProp(c, node, "phandle");
            uint linux = CheckPhandleProp(c, node, "linux,phandle");
            if (phandle == 0 && linux == 0) return;
            if (linux != 0 && phandle != 0 && phandle != linux)
                r.Fail(c, node, "mismatching 'phandle' and 'linux,phandle' properties");
            if (linux != 0 && phandle == 0) phandle = linux;
            var other = r.NodeByPhandle(r.Root, phandle);
            if (other != null && other != node)
            {
                r.Fail(c, node, $"duplicated phandle 0x{phandle:x} (seen before at {other.FullPath})");
                return;
            }
            node.Phandle = phandle;
            r.PhandleSet(node);
        });
        var nameIsString = With(Error("name_is_string", IsString), "name");
        var nameProperties = Error("name_properties", (c, node) =>
        {
            var prop = node.Prop("name");
            if (prop == null) return;
            var baseName = Encoding.Latin1.GetBytes(node.BaseName);
            if (prop.Length != baseName.Length + 1 || !prop.Value.AsSpan(0, baseName.Length).SequenceEqual(baseName))
                r.Fail(c, node, $"\"name\" property is incorrect (\"{prop.CString}\" instead of base node name)");
            else
                node.Props.Remove(prop); // correct, and therefore redundant
        }, nameIsString);
        var phandleReferences = Error("phandle_references", null, duplicateNodeNames, explicitPhandles);
        var pathReferences = Error("path_references", null, duplicateNodeNames);
        var omitUnusedNodes = Error("omit_unused_nodes", null, phandleReferences, pathReferences);

        // semantic checks
        var addressCellsIsCell = With(Warning("address_cells_is_cell", IsCell), "#address-cells");
        var sizeCellsIsCell = With(Warning("size_cells_is_cell", IsCell), "#size-cells");
        var deviceTypeIsString = With(Warning("device_type_is_string", IsString), "device_type");
        var modelIsString = With(Warning("model_is_string", IsString), "model");
        var statusIsString = With(Warning("status_is_string", IsString), "status");
        var labelIsString = With(Warning("label_is_string", IsString), "label");
        var compatibleIsStringList = With(Warning("compatible_is_string_list", IsStringList), "compatible");
        var namesIsStringList = Warning("names_is_string_list", (c, node) =>
        {
            foreach (var prop in node.Props.ToList())
            {
                if (!prop.Name.EndsWith("-names", StringComparison.Ordinal)) continue;
                c.Data = prop.Name;
                IsStringList(c, node);
            }
        });
        var aliasPaths = Warning("alias_paths", (c, node) =>
        {
            if (node.Name != "aliases") return;
            foreach (var prop in node.Props)
            {
                if (prop.Name is "phandle" or "linux,phandle") continue;
                if (prop.Length == 0 || Runner.NodeByPath(r.Root, prop.CString) == null)
                {
                    r.FailProp(c, node, prop, $"aliases property is not a valid node ({(prop.Length == 0 ? "(null)" : prop.CString)})");
                    continue;
                }
                if (Runner.Strspn(prop.Name, Lower + Digits + "-") != prop.Name.Length)
                    r.Fail(c, node, "aliases property name must include only lowercase and '-'");
            }
        });
        var addrSizeCells = Warning("addr_size_cells", (c, node) =>
        {
            node.AddrCells = -1;
            node.SizeCells = -1;
            if (node.Prop("#address-cells") is { } a) node.AddrCells = (int)a.Cell();
            if (node.Prop("#size-cells") is { } s) node.SizeCells = (int)s.Cell();
        }, addressCellsIsCell, sizeCellsIsCell);
        var regFormat = Warning("reg_format", (c, node) =>
        {
            var prop = node.Prop("reg");
            if (prop == null) return;
            if (node.Parent == null)
            {
                r.Fail(c, node, "Root node has a \"reg\" property");
                return;
            }
            if (prop.Length == 0) r.FailProp(c, node, prop, "property is empty");
            int addr = Runner.NodeAddrCells(node.Parent), size = Runner.NodeSizeCells(node.Parent);
            int entry = (addr + size) * 4;
            if (!IsMultipleOf(prop.Length, entry))
                r.FailProp(c, node, prop, $"property has invalid length ({prop.Length} bytes) (#address-cells == {addr}, #size-cells == {size})");
        }, addrSizeCells);

        void RangesFormat(Check c, CheckNode node)
        {
            var ranges = c.Data!;
            var prop = node.Prop(ranges);
            if (prop == null) return;
            if (node.Parent == null)
            {
                r.FailProp(c, node, prop, $"Root node has a \"{ranges}\" property");
                return;
            }
            int pAddr = Runner.NodeAddrCells(node.Parent), pSize = Runner.NodeSizeCells(node.Parent);
            int cAddr = Runner.NodeAddrCells(node), cSize = Runner.NodeSizeCells(node);
            int entry = (pAddr + cAddr + cSize) * 4;
            if (prop.Length == 0)
            {
                if (pAddr != cAddr)
                    r.FailProp(c, node, prop, $"empty \"{ranges}\" property but its #address-cells ({cAddr}) differs from {node.Parent.FullPath} ({pAddr})");
                if (pSize != cSize)
                    r.FailProp(c, node, prop, $"empty \"{ranges}\" property but its #size-cells ({cSize}) differs from {node.Parent.FullPath} ({pSize})");
            }
            else if (!IsMultipleOf(prop.Length, entry))
            {
                r.FailProp(c, node, prop, $"\"{ranges}\" property has invalid length ({prop.Length} bytes) (parent #address-cells == {pAddr}, child #address-cells == {cAddr}, #size-cells == {cSize})");
            }
        }
        var rangesFormat = With(Warning("ranges_format", RangesFormat, addrSizeCells), "ranges");
        var dmaRangesFormat = With(Warning("dma_ranges_format", RangesFormat, addrSizeCells), "dma-ranges");

        var pciBridge = Warning("pci_bridge", (c, node) =>
        {
            var prop = node.Prop("device_type");
            if (prop == null || prop.CString != "pci") return;
            node.Bus = PciBus;
            if (node.BaseName is not ("pci" or "pcie")) r.Fail(c, node, "node name is not \"pci\" or \"pcie\"");
            if (node.Prop("ranges") == null) r.Fail(c, node, "missing ranges for PCI bridge (or not a bridge)");
            if (Runner.NodeAddrCells(node) != 3) r.Fail(c, node, "incorrect #address-cells for PCI bridge");
            if (Runner.NodeSizeCells(node) != 2) r.Fail(c, node, "incorrect #size-cells for PCI bridge");
            prop = node.Prop("bus-range");
            if (prop == null) return;
            if (prop.Length != 8)
            {
                r.FailProp(c, node, prop, "value must be 2 cells");
                return;
            }
            if (prop.Cell(0) > prop.Cell(1)) r.FailProp(c, node, prop, "1st cell must be less than or equal to 2nd cell");
            if (prop.Cell(1) > 0xff) r.FailProp(c, node, prop, "maximum bus number must be less than 256");
        }, deviceTypeIsString, addrSizeCells);
        var pciDeviceBusNum = Warning("pci_device_bus_num", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != PciBus) return;
            var prop = node.Prop("reg");
            if (prop == null) return;
            uint bus = (prop.Cell(0) & 0x00ff0000) >> 16;
            uint min, max;
            prop = node.Parent.Prop("bus-range");
            if (prop == null) min = max = 0;
            else
            {
                min = prop.Cell(0);
                max = prop.Cell(1);
            }
            if (bus < min || bus > max)
                r.FailProp(c, node, prop, $"PCI bus number {bus} out of range, expected ({min} - {max})");
        }, regFormat, pciBridge);
        var pciDeviceReg = Warning("pci_device_reg", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != PciBus) return;
            var prop = node.Prop("reg");
            if (prop == null) return;
            if (prop.Cell(1) != 0 || prop.Cell(2) != 0) r.FailProp(c, node, prop, "PCI reg config space address cells 2 and 3 must be 0");
            uint reg = prop.Cell(0);
            uint dev = (reg & 0xf800) >> 11, func = (reg & 0x700) >> 8;
            if ((reg & 0xff000000) != 0) r.FailProp(c, node, prop, "PCI reg address is not configuration space");
            if ((reg & 0x000000ff) != 0) r.FailProp(c, node, prop, "PCI reg config space address register number must be 0");
            string unit = node.UnitName;
            if (func == 0 && unit == Clip(Runner.Hex(dev), 5)) return;
            var expected = Clip($"{dev:x},{func:x}", 5);
            if (unit == expected) return;
            r.Fail(c, node, $"PCI unit address format error, expected \"{expected}\"");
        }, regFormat, pciBridge);

        var simpleBusBridge = Warning("simple_bus_bridge", (c, node) =>
        {
            if (Runner.IsCompatible(node, "simple-bus")) node.Bus = SimpleBus;
        }, addrSizeCells, compatibleIsStringList);
        var simpleBusReg = Warning("simple_bus_reg", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != SimpleBus) return;
            int? cells = null;
            var prop = node.Prop("reg");
            if (prop != null) cells = 0;
            else
            {
                prop = node.Prop("ranges");
                if (prop is { Length: > 0 }) cells = Runner.NodeAddrCells(node); // skip the child address
            }
            if (cells == null)
            {
                if (node.Parent.Parent != null && node.Bus != SimpleBus) r.Fail(c, node, "missing or empty reg/ranges property");
                return;
            }
            ulong reg = 0;
            int size = Runner.NodeAddrCells(node.Parent);
            for (int i = 0; i < size; i++) reg = (reg << 32) | prop!.Cell(cells.Value + i);
            var expected = Runner.Hex(reg);
            if (node.UnitName != expected) r.Fail(c, node, $"simple-bus unit address format error, expected \"{expected}\"");
        }, regFormat, simpleBusBridge);

        var i2cBusBridge = Warning("i2c_bus_bridge", (c, node) =>
        {
            var b = node.BaseName;
            if (b is "i2c-bus" or "i2c-arb")
            {
                node.Bus = I2cBus;
            }
            else if (b == "i2c")
            {
                // dtc compares the child names using the parent's base name length: never true here
                foreach (var child in node.Children)
                    if (node.BaseNameLength == "i2c-bus".Length && child.Name.StartsWith("i2c-bus", StringComparison.Ordinal)) return;
                node.Bus = I2cBus;
            }
            else return;
            if (!node.AnyChildren) return;
            if (Runner.NodeAddrCells(node) != 1) r.Fail(c, node, "incorrect #address-cells for I2C bus");
            if (Runner.NodeSizeCells(node) != 0) r.Fail(c, node, "incorrect #size-cells for I2C bus");
        }, addrSizeCells);
        var i2cBusReg = Warning("i2c_bus_reg", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != I2cBus) return;
            var prop = node.Prop("reg");
            if (prop == null)
            {
                r.Fail(c, node, "missing or empty reg property");
                return;
            }
            const uint ownSlave = 1u << 30, tenBit = 1u << 31;
            uint reg = prop.Cell(0) & ~ownSlave;
            var expected = Runner.Hex(reg);
            if (node.UnitName != expected) r.Fail(c, node, $"I2C bus unit address format error, expected \"{expected}\"");
            for (int i = 0, len = prop.Length; len > 0; len -= 4, i++)
            {
                reg = prop.Cell(i) & ~ownSlave;
                if ((reg & tenBit) != 0 && (reg & ~tenBit) > 0x3ff)
                    r.FailProp(c, node, prop, $"I2C address must be less than 10-bits, got \"0x{reg:x}\"");
                else if (reg > 0x7f)
                    r.FailProp(c, node, prop, $"I2C address must be less than 7-bits, got \"0x{reg:x}\". Set I2C_TEN_BIT_ADDRESS for 10 bit addresses or fix the property");
            }
        }, regFormat, i2cBusBridge);

        var spiBusBridge = Warning("spi_bus_bridge", (c, node) =>
        {
            int spiAddrCells = 1;
            if (node.BaseName == "spi")
            {
                node.Bus = SpiBus;
            }
            else
            {
                // SPI buses without the proper node name
                if (Runner.NodeAddrCells(node) != 1 || Runner.NodeSizeCells(node) != 0) return;
                foreach (var child in node.Children)
                {
                    if (child.Props.Any(p => p.Name.StartsWith("spi-", StringComparison.Ordinal))) node.Bus = SpiBus;
                    if (node.Bus == SpiBus) break;
                }
                if (node.Bus == SpiBus && node.Prop("reg") != null) r.Fail(c, node, "node name for SPI buses should be 'spi'");
            }
            if (node.Bus != SpiBus || !node.AnyChildren) return;
            if (node.Prop("spi-slave") != null) spiAddrCells = 0;
            if (Runner.NodeAddrCells(node) != spiAddrCells) r.Fail(c, node, "incorrect #address-cells for SPI bus");
            if (Runner.NodeSizeCells(node) != 0) r.Fail(c, node, "incorrect #size-cells for SPI bus");
        }, addrSizeCells);
        var spiBusReg = Warning("spi_bus_reg", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != SpiBus) return;
            if (node.Parent.Prop("spi-slave") != null) return;
            var prop = node.Prop("reg");
            if (prop == null)
            {
                r.Fail(c, node, "missing or empty reg property");
                return;
            }
            var expected = Runner.Hex(prop.Cell(0));
            if (node.UnitName != expected) r.Fail(c, node, $"SPI bus unit address format error, expected \"{expected}\"");
        }, regFormat, spiBusBridge);

        var unitAddressFormat = Warning("unit_address_format", (c, node) =>
        {
            var unit = node.UnitName;
            if (node.Parent?.Bus != null) return;
            if (unit.Length == 0) return;
            if (unit.StartsWith("0x", StringComparison.Ordinal))
            {
                r.Fail(c, node, "unit name should not have leading \"0x\"");
                unit = unit[2..];
            }
            if (unit.Length >= 2 && unit[0] == '0' && char.IsAsciiHexDigit(unit[1]))
                r.Fail(c, node, "unit name should not have leading 0s");
        }, nodeNameFormat, pciBridge, simpleBusBridge);

        // style checks
        var avoidDefaultAddrSize = Warning("avoid_default_addr_size", (c, node) =>
        {
            if (node.Parent == null) return;
            if (node.Prop("reg") == null && node.Prop("ranges") == null) return;
            if (node.Parent.AddrCells == -1) r.Fail(c, node, "Relying on default #address-cells value");
            if (node.Parent.SizeCells == -1) r.Fail(c, node, "Relying on default #size-cells value");
        }, addrSizeCells);
        var avoidUnnecessaryAddrSize = Warning("avoid_unnecessary_addr_size", (c, node) =>
        {
            if (node.Parent == null || node.AddrCells < 0 || node.SizeCells < 0) return;
            if (node.Prop("ranges") != null || node.Prop("dma-ranges") != null || !node.AnyChildren) return;
            if (!node.Children.Any(ch => ch.Prop("reg") != null))
                r.Fail(c, node, "unnecessary #address-cells/#size-cells without \"ranges\", \"dma-ranges\" or child \"reg\" property");
        }, avoidDefaultAddrSize);

        void UniqueUnitAddress(Check c, CheckNode node, bool disableCheck)
        {
            if (node.AddrCells < 0 || node.SizeCells < 0) return;
            if (!node.AnyChildren) return;
            foreach (var a in node.Children)
            {
                var addrA = a.UnitName;
                if (addrA.Length == 0) continue;
                if (disableCheck && Runner.IsDisabled(a)) continue;
                foreach (var b in node.Children)
                {
                    if (a == b) break;
                    if (disableCheck && Runner.IsDisabled(b)) continue;
                    if (addrA == b.UnitName) r.Fail(c, b, $"duplicate unit-address (also used in node {a.FullPath})");
                }
            }
        }
        var uniqueUnitAddress = Warning("unique_unit_address", (c, n) => UniqueUnitAddress(c, n, false), avoidDefaultAddrSize);
        var uniqueUnitAddressIfEnabled = Off("unique_unit_address_if_enabled", (c, n) => UniqueUnitAddress(c, n, true), avoidDefaultAddrSize);

        var obsoleteChosenInterruptController = Warning("obsolete_chosen_interrupt_controller", (c, node) =>
        {
            if (node != r.Root) return;
            var chosen = Runner.NodeByPath(r.Root, "/chosen");
            if (chosen?.Prop("interrupt-controller") is { } prop)
                r.FailProp(c, node, prop, "/chosen has obsolete \"interrupt-controller\" property");
        });
        var chosenNodeIsRoot = Warning("chosen_node_is_root", (c, node) =>
        {
            if (node.Name != "chosen") return;
            if (node.Parent != r.Root) r.Fail(c, node, "chosen node must be at root node");
        });
        var chosenNodeBootargs = Warning("chosen_node_bootargs", (c, node) =>
        {
            if (node.Name != "chosen") return;
            var prop = node.Prop("bootargs");
            if (prop == null) return;
            c.Data = prop.Name;
            IsString(c, node);
        });
        var chosenNodeStdoutPath = Warning("chosen_node_stdout_path", (c, node) =>
        {
            if (node.Name != "chosen") return;
            var prop = node.Prop("stdout-path");
            if (prop == null)
            {
                prop = node.Prop("linux,stdout-path");
                if (prop == null) return;
                r.FailProp(c, node, prop, "Use 'stdout-path' instead");
            }
            c.Data = prop.Name;
            IsString(c, node);
        });

        void PhandleArgs(Check c, CheckNode node, CheckProp prop, Provider provider)
        {
            if (!IsMultipleOf(prop.Length, 4))
            {
                r.FailProp(c, node, prop, $"property size ({prop.Length}) is invalid, expected multiple of 4");
                return;
            }
            uint cellsize = 0;
            uint count = (uint)prop.Length / 4;
            for (uint cell = 0; cell < count; cell = unchecked(cell + cellsize + 1))
            {
                uint phandle = prop.Cell((int)cell);
                // a 0 or -1 cell skips an optional entry
                if (!Runner.PhandleIsValid(phandle))
                {
                    if (r.IsPlugin) break; // an overlay with external references
                    cellsize = 0;
                    continue;
                }
                if (prop.HasMarkers && prop.PhandleRefs?.Contains((int)(cell * 4)) != true)
                    r.FailProp(c, node, prop, $"cell {cell} is not a phandle reference");
                var providerNode = r.NodeByPhandle(r.Root, phandle);
                if (providerNode == null)
                {
                    r.FailProp(c, node, prop, $"Could not get phandle node for (cell {cell})");
                    break;
                }
                var cellProp = providerNode.Prop(provider.CellName);
                if (cellProp != null) cellsize = cellProp.Cell();
                else if (provider.Optional) cellsize = 0;
                else
                {
                    r.Fail(c, node, $"Missing property '{provider.CellName}' in node {providerNode.FullPath} or bad phandle (referred from {prop.Name}[{cell}])");
                    break;
                }
                uint expected = unchecked((cell + cellsize + 1) * 4);
                if (expected <= cell || (uint)prop.Length < expected)
                {
                    r.FailProp(c, node, prop, $"property size ({prop.Length}) too small for cell size {cellsize}");
                    break;
                }
            }
        }

        var providers = new List<Check>();
        (Check Property, Check IsCell) ProviderChecks(string nm, string propName, string cellsName, bool optional = false)
        {
            var isCell = With(Warning(nm + "_is_cell", IsCell), cellsName);
            var provider = new Provider(propName, cellsName, optional);
            var property = Warning(nm + "_property", (c, node) =>
            {
                if (node.Prop(provider.PropName) is { } prop) PhandleArgs(c, node, prop, provider);
            }, isCell, phandleReferences);
            providers.Add(property);
            providers.Add(isCell);
            return (property, isCell);
        }
        ProviderChecks("clocks", "clocks", "#clock-cells");
        ProviderChecks("cooling_device", "cooling-device", "#cooling-cells");
        ProviderChecks("dmas", "dmas", "#dma-cells");
        ProviderChecks("hwlocks", "hwlocks", "#hwlock-cells");
        var (_, interruptsExtendedIsCell) = ProviderChecks("interrupts_extended", "interrupts-extended", "#interrupt-cells");
        ProviderChecks("io_channels", "io-channels", "#io-channel-cells");
        ProviderChecks("iommus", "iommus", "#iommu-cells");
        ProviderChecks("mboxes", "mboxes", "#mbox-cells");
        ProviderChecks("msi_parent", "msi-parent", "#msi-cells", true);
        ProviderChecks("mux_controls", "mux-controls", "#mux-control-cells");
        ProviderChecks("phys", "phys", "#phy-cells");
        ProviderChecks("power_domains", "power-domains", "#power-domain-cells");
        ProviderChecks("pwms", "pwms", "#pwm-cells");
        ProviderChecks("resets", "resets", "#reset-cells");
        ProviderChecks("sound_dai", "sound-dai", "#sound-dai-cells");
        ProviderChecks("thermal_sensors", "thermal-sensors", "#thermal-sensor-cells");

        static bool IsGpio(CheckProp p)
        {
            // *-gpios and *-gpio can appear in other property names (one known false match)
            if (p.Name.EndsWith(",nr-gpios", StringComparison.Ordinal)) return false;
            return p.Name.EndsWith("-gpios", StringComparison.Ordinal) || p.Name == "gpios" ||
                   p.Name.EndsWith("-gpio", StringComparison.Ordinal) || p.Name == "gpio";
        }
        var deprecatedGpioProperty = Off("deprecated_gpio_property", (c, node) =>
        {
            foreach (var prop in node.Props)
                if (IsGpio(prop) && prop.Name.EndsWith("gpio", StringComparison.Ordinal))
                    r.FailProp(c, node, prop, "'[*-]gpio' is deprecated, use '[*-]gpios' instead");
        });
        var gpiosProperty = Warning("gpios_property", (c, node) =>
        {
            // GPIO hog nodes have a 'gpios' property of their own
            if (node.Prop("gpio-hog") != null) return;
            foreach (var prop in node.Props)
                if (IsGpio(prop)) PhandleArgs(c, node, prop, new Provider(prop.Name, "#gpio-cells"));
        }, phandleReferences);

        var interruptsProperty = Warning("interrupts_property", (c, node) =>
        {
            var irqProp = node.Prop("interrupts");
            if (irqProp == null) return;
            if (!IsMultipleOf(irqProp.Length, 4))
                r.FailProp(c, node, irqProp, $"size ({irqProp.Length}) is invalid, expected multiple of 4");
            CheckNode? irqNode = null;
            CheckProp? prop = null;
            var parent = node;
            while (parent != null && prop == null)
            {
                if (parent != node && Runner.IsInterruptProvider(parent))
                {
                    irqNode = parent;
                    break;
                }
                prop = parent.Prop("interrupt-parent");
                if (prop != null)
                {
                    uint phandle = prop.Cell();
                    if (!Runner.PhandleIsValid(phandle))
                    {
                        if (r.IsPlugin) return; // an overlay with external references
                        r.FailProp(c, parent, prop, "Invalid phandle");
                        continue;
                    }
                    irqNode = r.NodeByPhandle(r.Root, phandle);
                    if (irqNode == null)
                    {
                        r.FailProp(c, parent, prop, "Bad phandle");
                        return;
                    }
                    if (!Runner.IsInterruptProvider(irqNode))
                        r.Fail(c, irqNode, "Missing interrupt-controller or interrupt-map property");
                    break;
                }
                parent = parent.Parent;
            }
            if (irqNode == null)
            {
                r.Fail(c, node, "Missing interrupt-parent");
                return;
            }
            prop = irqNode.Prop("#interrupt-cells");
            if (prop == null) return; // reported by interrupt_provider
            uint irqCells = prop.Cell();
            if (!IsMultipleOf(irqProp.Length, unchecked((int)(irqCells * 4))))
                r.FailProp(c, node, prop, $"size is ({irqProp.Length}), expected multiple of {unchecked((int)(irqCells * 4))}");
        });
        var interruptProvider = Warning("interrupt_provider", (c, node) =>
        {
            bool provider = Runner.IsInterruptProvider(node);
            var prop = node.Prop("#interrupt-cells");
            if (provider && prop == null)
            {
                r.Fail(c, node, "Missing '#interrupt-cells' in interrupt provider");
                return;
            }
            if (!provider && prop != null) r.Fail(c, node, "'#interrupt-cells' found, but node is not an interrupt provider");
        }, interruptsExtendedIsCell);
        var interruptMap = Warning("interrupt_map", (c, node) =>
        {
            var map = node.Prop("interrupt-map");
            if (map == null) return;
            if (node.AddrCells < 0)
            {
                r.Fail(c, node, "Missing '#address-cells' in interrupt-map provider");
                return;
            }
            ulong cellsize = (ulong)Runner.NodeAddrCells(node) + (node.Prop("#interrupt-cells")?.Cell() ?? 0);
            var mask = node.Prop("interrupt-map-mask");
            if (mask != null && (ulong)mask.Length != cellsize * 4)
                r.FailProp(c, node, mask, $"property size ({mask.Length}) is invalid, expected {cellsize * 4}");
            if (!IsMultipleOf(map.Length, 4))
            {
                r.FailProp(c, node, map, $"property size ({map.Length}) is invalid, expected multiple of 4");
                return;
            }
            ulong mapCells = (ulong)map.Length / 4;
            for (ulong cell = 0; cell < mapCells;)
            {
                if (cell + cellsize >= mapCells)
                {
                    r.FailProp(c, node, map, $"property size ({map.Length}) too small, expected > {(cell + cellsize) * 4}");
                    break;
                }
                cell += cellsize;
                int phandle = unchecked((int)map.Cell((int)cell));
                if (!Runner.PhandleIsValid(unchecked((uint)phandle)))
                {
                    if (!r.IsPlugin) r.FailProp(c, node, map, $"Cell {cell} is not a phandle({phandle})");
                    break;
                }
                var providerNode = r.NodeByPhandle(r.Root, unchecked((uint)phandle));
                if (providerNode == null)
                {
                    r.FailProp(c, node, map, $"Could not get phandle({phandle}) node for (cell {cell})");
                    break;
                }
                var cellProp = providerNode.Prop("#interrupt-cells");
                if (cellProp == null)
                {
                    r.Fail(c, node, $"Missing property '#interrupt-cells' in node {providerNode.FullPath} or bad phandle (referred from interrupt-map[{cell}])");
                    break;
                }
                ulong parentCells = cellProp.Cell();
                if (providerNode.Prop("#address-cells") is { } ac) parentCells += ac.Cell();
                cell += 1 + parentCells;
            }
        }, phandleReferences, addrSizeCells, interruptProvider);

        // OF graph
        var graphNodes = Warning("graph_nodes", (c, node) =>
        {
            foreach (var child in node.Children)
            {
                if (!(child.BaseName == "endpoint" || child.Prop("remote-endpoint") != null)) continue;
                node.Bus = GraphPortBus;
                // the parent of 'port' nodes is either 'ports' or a device
                if (node.Parent != null && node.Parent.Bus == null && (node.Parent.Name == "ports" || node.Prop("reg") != null))
                    node.Parent.Bus = GraphPortsBus;
                break;
            }
        });
        var graphChildAddress = Warning("graph_child_address", (c, node) =>
        {
            if (node.Bus != GraphPortsBus && node.Bus != GraphPortBus) return;
            int cnt = 0;
            foreach (var child in node.Children)
            {
                // no error with any non-zero unit address
                if (child.Prop("reg") is { } prop && prop.Cell() != 0) return;
                cnt++;
            }
            if (cnt == 1 && node.AddrCells != -1)
                r.Fail(c, node, $"graph node has single child node '{node.FirstChildName}', #address-cells/#size-cells are not necessary");
        }, graphNodes);

        void GraphReg(Check c, CheckNode node)
        {
            var prop = node.Prop("reg");
            if (prop == null) return;
            if (prop.Length != 4)
            {
                r.Fail(c, node, "graph node malformed 'reg' property");
                return;
            }
            var expected = Clip(Runner.Hex(prop.Cell()), 8);
            if (node.UnitName != expected) r.Fail(c, node, $"graph node unit address error, expected \"{expected}\"");
            if (node.Parent!.AddrCells != 1)
                r.FailProp(c, node, node.Prop("#address-cells"), $"graph node '#address-cells' is {node.Parent.AddrCells}, must be 1");
            if (node.Parent.SizeCells != 0)
                r.FailProp(c, node, node.Prop("#size-cells"), $"graph node '#size-cells' is {node.Parent.SizeCells}, must be 0");
        }
        var graphPort = Warning("graph_port", (c, node) =>
        {
            if (node.Bus != GraphPortBus) return;
            if (node.BaseName != "port") r.Fail(c, node, "graph port node name should be 'port'");
            GraphReg(c, node);
        }, graphNodes);

        CheckNode? RemoteEndpoint(Check c, CheckNode endpoint)
        {
            var prop = endpoint.Prop("remote-endpoint");
            if (prop == null) return null;
            uint phandle = prop.Cell();
            if (!Runner.PhandleIsValid(phandle)) return null; // an overlay with external references
            var node = r.NodeByPhandle(r.Root, phandle);
            if (node == null) r.FailProp(c, endpoint, prop, "graph phandle is not valid");
            return node;
        }
        var graphEndpoint = Warning("graph_endpoint", (c, node) =>
        {
            if (node.Parent == null || node.Parent.Bus != GraphPortBus) return;
            if (node.BaseName != "endpoint") r.Fail(c, node, "graph endpoint node name should be 'endpoint'");
            GraphReg(c, node);
            var remote = RemoteEndpoint(c, node);
            if (remote == null) return;
            if (RemoteEndpoint(c, remote) != node)
                r.Fail(c, node, $"graph connection to node '{remote.FullPath}' is not bidirectional");
        }, graphNodes);

        return
        [
            duplicateNodeNames, duplicatePropertyNames,
            nodeNameChars, nodeNameFormat, propertyNameChars,
            nameIsString, nameProperties, nodeNameVsPropertyName,
            duplicateLabel,
            explicitPhandles,
            phandleReferences, pathReferences,
            omitUnusedNodes,
            addressCellsIsCell, sizeCellsIsCell,
            deviceTypeIsString, modelIsString, statusIsString,
            labelIsString,
            compatibleIsStringList, namesIsStringList,
            propertyNameCharsStrict,
            nodeNameCharsStrict,
            addrSizeCells, regFormat, rangesFormat, dmaRangesFormat,
            unitAddressVsReg,
            unitAddressFormat,
            pciBridge,
            pciDeviceReg,
            pciDeviceBusNum,
            simpleBusBridge,
            simpleBusReg,
            i2cBusBridge,
            i2cBusReg,
            spiBusBridge,
            spiBusReg,
            avoidDefaultAddrSize,
            avoidUnnecessaryAddrSize,
            uniqueUnitAddress,
            uniqueUnitAddressIfEnabled,
            obsoleteChosenInterruptController,
            chosenNodeIsRoot, chosenNodeBootargs, chosenNodeStdoutPath,
            .. providers,
            deprecatedGpioProperty,
            gpiosProperty,
            interruptsProperty,
            interruptProvider,
            interruptMap,
            aliasPaths,
            graphNodes, graphChildAddress, graphPort, graphEndpoint,
            alwaysFail,
        ];
    }

    private static bool IsMultipleOf(int multiple, int divisor) => divisor == 0 ? multiple == 0 : multiple % divisor == 0;

    /// <summary>snprintf into a buffer of <paramref name="size"/> bytes: at most size - 1 characters.</summary>
    private static string Clip(string s, int size) => s.Length < size ? s : s[..(size - 1)];
}
