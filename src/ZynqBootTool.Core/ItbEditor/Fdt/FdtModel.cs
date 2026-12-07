using System.Text;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fdt;

public sealed class FdtException(string message) : Exception(message);

/// <summary>A property of a device tree node.</summary>
public sealed class FdtProperty
{
    public FdtProperty(string name, byte[]? value = null)
    {
        Name = name;
        Value = value ?? [];
    }

    public string Name { get; set; }
    public byte[] Value { get; set; }
    public List<string> Labels { get; } = [];

    public int Length => Value.Length;
    public bool IsEmpty => Value.Length == 0;

    public uint AsU32(int index = 0) =>
        Value.Length >= (index + 1) * 4 ? BigEndian.ReadU32(Value, index * 4) : throw new FdtException($"Property '{Name}' is not a 32-bit cell");

    public ulong AsU64() =>
        Value.Length == 8 ? BigEndian.ReadU64(Value, 0) :
        Value.Length == 4 ? BigEndian.ReadU32(Value, 0) :
        throw new FdtException($"Property '{Name}' is not a 32/64-bit value");

    public bool TryGetU32(out uint value)
    {
        value = 0;
        if (Value.Length != 4) return false;
        value = BigEndian.ReadU32(Value, 0);
        return true;
    }

    /// <summary>Returns the first string (up to the first NUL).</summary>
    public string AsString()
    {
        int end = Array.IndexOf(Value, (byte)0);
        if (end < 0) end = Value.Length;
        return Encoding.UTF8.GetString(Value, 0, end);
    }

    public List<string> AsStringList()
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < Value.Length; i++)
        {
            if (Value[i] == 0)
            {
                list.Add(Encoding.UTF8.GetString(Value, start, i - start));
                start = i + 1;
            }
        }
        if (start < Value.Length) list.Add(Encoding.UTF8.GetString(Value, start, Value.Length - start));
        return list;
    }

    public uint[] AsCells()
    {
        var cells = new uint[Value.Length / 4];
        for (int i = 0; i < cells.Length; i++) cells[i] = BigEndian.ReadU32(Value, i * 4);
        return cells;
    }

    public FdtProperty Clone()
    {
        var p = new FdtProperty(Name, (byte[])Value.Clone());
        p.Labels.AddRange(Labels);
        return p;
    }

    public override string ToString() => $"{Name} [{Value.Length}]";
}

/// <summary>A node of a device tree.</summary>
public sealed class FdtNode
{
    public FdtNode(string name) => Name = name;

    public string Name { get; set; }
    public FdtNode? Parent { get; internal set; }
    public List<FdtProperty> Properties { get; } = [];
    public List<FdtNode> Children { get; } = [];
    public List<string> Labels { get; } = [];

    /// <summary>Node name without the unit address part.</summary>
    public string BaseName => Name.Contains('@') ? Name[..Name.IndexOf('@')] : Name;

    public string UnitAddress => Name.Contains('@') ? Name[(Name.IndexOf('@') + 1)..] : "";

    public bool IsRoot => Parent == null;

    public string Path
    {
        get
        {
            if (Parent == null) return "/";
            var parts = new Stack<string>();
            for (var n = this; n.Parent != null; n = n.Parent) parts.Push(n.Name);
            return "/" + string.Join('/', parts);
        }
    }

    public FdtProperty? GetProperty(string name) => Properties.Find(p => p.Name == name);

    public string? GetString(string name) => GetProperty(name)?.AsString();

    public uint? GetU32(string name) => GetProperty(name) is { } p && p.TryGetU32(out var v) ? v : null;

    public FdtProperty SetProperty(string name, byte[] value)
    {
        var p = GetProperty(name);
        if (p != null)
        {
            p.Value = value;
            return p;
        }
        p = new FdtProperty(name, value);
        Properties.Add(p);
        return p;
    }

    /// <summary>Like <see cref="SetProperty"/> but a new property is inserted first (libfdt/mkimage order).</summary>
    public FdtProperty SetPropertyFirst(string name, byte[] value)
    {
        var p = GetProperty(name);
        if (p != null)
        {
            p.Value = value;
            return p;
        }
        p = new FdtProperty(name, value);
        Properties.Insert(0, p);
        return p;
    }

    public FdtProperty SetString(string name, string value) => SetProperty(name, BigEndian.CString(value));
    public FdtProperty SetStringList(string name, IEnumerable<string> values) => SetProperty(name, BigEndian.CStringList(values));
    public FdtProperty SetU32(string name, uint value) => SetProperty(name, BigEndian.U32(value));

    public bool RemoveProperty(string name) => Properties.RemoveAll(p => p.Name == name) > 0;

    public FdtNode? GetChild(string name) => Children.Find(c => c.Name == name);

    public FdtNode AddChild(FdtNode child, int index = -1)
    {
        if (GetChild(child.Name) != null) throw new FdtException($"Node '{Path}' already has a child named '{child.Name}'");
        child.Parent = this;
        if (index < 0 || index > Children.Count) Children.Add(child);
        else Children.Insert(index, child);
        return child;
    }

    public FdtNode GetOrAddChild(string name) => GetChild(name) ?? AddChild(new FdtNode(name));

    public bool RemoveChild(FdtNode child)
    {
        if (!Children.Remove(child)) return false;
        child.Parent = null;
        return true;
    }

    /// <summary>Find node by absolute path ("/images/kernel-1") or relative path.</summary>
    public FdtNode? FindNode(string path)
    {
        var node = this;
        if (path.StartsWith('/'))
        {
            while (node.Parent != null) node = node.Parent;
        }
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = node.GetChild(part);
            if (next == null && !part.Contains('@'))
            {
                // allow matching "cpu" against "cpu@0" if unique
                var candidates = node.Children.Where(c => c.BaseName == part).ToList();
                if (candidates.Count == 1) next = candidates[0];
            }
            if (next == null) return null;
            node = next;
        }
        return node;
    }

    public IEnumerable<FdtNode> DescendantsAndSelf()
    {
        yield return this;
        foreach (var c in Children)
            foreach (var d in c.DescendantsAndSelf())
                yield return d;
    }

    public FdtNode Clone()
    {
        var n = new FdtNode(Name);
        n.Labels.AddRange(Labels);
        foreach (var p in Properties) n.Properties.Add(p.Clone());
        foreach (var c in Children)
        {
            var cc = c.Clone();
            cc.Parent = n;
            n.Children.Add(cc);
        }
        return n;
    }

    public override string ToString() => Name.Length == 0 ? "/" : Name;
}

public readonly record struct FdtReserveEntry(ulong Address, ulong Size);

/// <summary>A complete flattened device tree.</summary>
public sealed class FdtTree
{
    public FdtTree() : this(new FdtNode("")) { }

    public FdtTree(FdtNode root)
    {
        Root = root;
        root.Parent = null;
    }

    public FdtNode Root { get; set; }
    public List<FdtReserveEntry> ReserveMap { get; } = [];
    public uint BootCpuId { get; set; }

    /// <summary>Version read from the blob (17 for new trees).</summary>
    public uint Version { get; set; } = 17;

    /// <summary>Header "totalsize" of the blob the tree was read from (0 for new trees).</summary>
    public uint SourceTotalSize { get; set; }

    /// <summary>
    /// Strings block of the blob the tree was read from. Re-used as a prefix when writing so that
    /// unchanged regions stay byte-identical (keeps FIT signatures valid when nothing was modified).
    /// </summary>
    public byte[]? SourceStrings { get; set; }

    public FdtNode? FindNode(string path) => Root.FindNode(path);

    public FdtNode? FindByPhandle(uint phandle) =>
        Root.DescendantsAndSelf().FirstOrDefault(n =>
            (n.GetU32("phandle") ?? n.GetU32("linux,phandle")) == phandle);

    public FdtTree Clone()
    {
        var t = new FdtTree(Root.Clone()) { BootCpuId = BootCpuId, Version = Version, SourceTotalSize = SourceTotalSize, SourceStrings = SourceStrings };
        t.ReserveMap.AddRange(ReserveMap);
        return t;
    }
}
