using System.Text;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fdt;

/// <summary>Reads and writes the binary flattened device tree format (DTB, version 16/17).</summary>
public static class FdtBlob
{
    public const uint Magic = 0xd00dfeed;
    public const int HeaderSize = 40;

    private const uint FDT_BEGIN_NODE = 1;
    private const uint FDT_END_NODE = 2;
    private const uint FDT_PROP = 3;
    private const uint FDT_NOP = 4;
    private const uint FDT_END = 9;

    public static bool HasMagic(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize && BigEndian.ReadU32(data, 0) == Magic;

    /// <summary>Returns the header "totalsize" value or 0 if not a FDT.</summary>
    public static uint GetTotalSize(ReadOnlySpan<byte> data) =>
        HasMagic(data) ? BigEndian.ReadU32(data, 4) : 0;

    public static FdtTree Read(byte[] blob) => Read(blob.AsSpan());

    public static FdtTree Read(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < HeaderSize) throw new FdtException("File is too small to be a device tree blob");
        if (BigEndian.ReadU32(blob, 0) != Magic) throw new FdtException("Bad FDT magic (expected 0xd00dfeed)");

        uint totalSize = BigEndian.ReadU32(blob, 4);
        uint offStruct = BigEndian.ReadU32(blob, 8);
        uint offStrings = BigEndian.ReadU32(blob, 12);
        uint offRsv = BigEndian.ReadU32(blob, 16);
        uint version = BigEndian.ReadU32(blob, 20);
        uint lastComp = BigEndian.ReadU32(blob, 24);
        uint bootCpu = BigEndian.ReadU32(blob, 28);
        uint sizeStrings = BigEndian.ReadU32(blob, 32);
        uint sizeStruct = version >= 17 ? BigEndian.ReadU32(blob, 36) : 0;

        if (lastComp > 17) throw new FdtException($"Unsupported FDT version (last compatible {lastComp})");
        if (version < 16) throw new FdtException($"Unsupported FDT version {version} (need 16 or newer)");
        if (totalSize > blob.Length) throw new FdtException($"FDT totalsize ({totalSize}) exceeds file size ({blob.Length})");
        if (offStruct >= totalSize || offStrings > totalSize || offRsv >= totalSize)
            throw new FdtException("FDT header offsets are out of range");

        var data = blob[..(int)totalSize];
        var tree = new FdtTree { Version = version, BootCpuId = bootCpu, SourceTotalSize = totalSize };

        // memory reservation map
        int p = (int)offRsv;
        while (true)
        {
            if (p + 16 > data.Length) throw new FdtException("Truncated memory reservation map");
            ulong addr = BigEndian.ReadU64(data, p);
            ulong size = BigEndian.ReadU64(data, p + 8);
            p += 16;
            if (addr == 0 && size == 0) break;
            tree.ReserveMap.Add(new FdtReserveEntry(addr, size));
        }

        int stringsEnd = (int)Math.Min(offStrings + (ulong)sizeStrings, totalSize);
        int structEnd = sizeStruct > 0 ? (int)Math.Min(offStruct + (ulong)sizeStruct, totalSize) : (int)totalSize;
        var stringsArr = data[(int)offStrings..stringsEnd].ToArray();
        tree.SourceStrings = stringsArr;
        var nameCache = new Dictionary<uint, string>();

        string GetString(uint off)
        {
            var strings = stringsArr.AsSpan();
            if (nameCache.TryGetValue(off, out var s)) return s;
            if (off >= strings.Length) throw new FdtException($"Property name offset {off} is outside the strings block");
            int end = strings[(int)off..].IndexOf((byte)0);
            if (end < 0) throw new FdtException("Unterminated string in strings block");
            s = Encoding.UTF8.GetString(strings.Slice((int)off, end));
            nameCache[off] = s;
            return s;
        }

        p = (int)offStruct;
        FdtNode? current = null;
        FdtNode? root = null;
        bool done = false;
        while (!done)
        {
            if (p + 4 > structEnd) throw new FdtException("Unexpected end of structure block");
            uint token = BigEndian.ReadU32(data, p);
            p += 4;
            switch (token)
            {
                case FDT_BEGIN_NODE:
                {
                    int end = data[p..structEnd].IndexOf((byte)0);
                    if (end < 0) throw new FdtException("Unterminated node name");
                    string name = Encoding.UTF8.GetString(data.Slice(p, end));
                    p = BigEndian.Align(p + end + 1, 4);
                    var node = new FdtNode(name);
                    if (current == null)
                    {
                        if (root != null) throw new FdtException("Multiple root nodes in structure block");
                        root = node;
                        node.Name = "";
                    }
                    else
                    {
                        node.Parent = current;
                        current.Children.Add(node);
                    }
                    current = node;
                    break;
                }
                case FDT_END_NODE:
                    if (current == null) throw new FdtException("Unbalanced FDT_END_NODE");
                    current = current.Parent;
                    break;
                case FDT_PROP:
                {
                    if (current == null) throw new FdtException("Property outside of a node");
                    if (p + 8 > structEnd) throw new FdtException("Truncated property header");
                    uint len = BigEndian.ReadU32(data, p);
                    uint nameOff = BigEndian.ReadU32(data, p + 4);
                    p += 8;
                    if (p + (long)len > structEnd) throw new FdtException("Property value exceeds structure block");
                    var value = data.Slice(p, (int)len).ToArray();
                    p = BigEndian.Align(p + (int)len, 4);
                    current.Properties.Add(new FdtProperty(GetString(nameOff), value));
                    break;
                }
                case FDT_NOP:
                    break;
                case FDT_END:
                    done = true;
                    break;
                default:
                    throw new FdtException($"Unknown structure token 0x{token:x8} at offset 0x{p - 4:x}");
            }
        }
        if (root == null) throw new FdtException("No root node found");
        if (current != null) throw new FdtException("Structure block ended inside a node");
        tree.Root = root;
        return tree;
    }

    /// <summary>Options for <see cref="Write"/>.</summary>
    public sealed class WriteOptions
    {
        /// <summary>Extra zero bytes appended after the strings block (like dtc -p).</summary>
        public int Padding { get; set; }

        /// <summary>Minimum total size (like dtc -S).</summary>
        public int MinSize { get; set; }

        /// <summary>Total size is rounded up to this alignment (like dtc -a / mkimage -B).</summary>
        public int Align { get; set; } = 1;

        /// <summary>Re-use the strings block of the source blob as a prefix (default true).</summary>
        public bool PreserveSourceStrings { get; set; } = true;
    }

    public static byte[] Write(FdtTree tree, WriteOptions? options = null)
    {
        options ??= new WriteOptions();
        var structMs = new MemoryStream();
        var strings = new MemoryStream();
        var stringsCache = new Dictionary<string, int>();
        if (options.PreserveSourceStrings && tree.SourceStrings is { Length: > 0 } src)
        {
            // Keep the whole table, like libfdt does when a blob is edited in place: FIT configuration
            // signatures cover the strings block up to the length stored in "hashed-strings", so its
            // existing bytes must stay where they are even when a name is no longer used (for
            // example "data" after moving image data out with mkimage -E). New names are appended.
            strings.Write(src);
        }

        int AddString(string s)
        {
            if (stringsCache.TryGetValue(s, out var off)) return off;
            // dtc reuses any existing occurrence (including suffixes of other names)
            var needle = BigEndian.CString(s);
            var buf = strings.GetBuffer().AsSpan(0, (int)strings.Length);
            int idx = buf.IndexOf(needle);
            if (idx < 0)
            {
                idx = (int)strings.Length;
                strings.Write(needle);
            }
            stringsCache[s] = idx;
            return idx;
        }

        void W32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BigEndian.WriteU32(b, 0, v);
            structMs.Write(b);
        }

        void Pad()
        {
            while (structMs.Length % 4 != 0) structMs.WriteByte(0);
        }

        void WriteNode(FdtNode node, bool isRoot)
        {
            W32(FDT_BEGIN_NODE);
            structMs.Write(BigEndian.CString(isRoot ? "" : node.Name));
            Pad();
            foreach (var prop in node.Properties)
            {
                W32(FDT_PROP);
                W32((uint)prop.Value.Length);
                W32((uint)AddString(prop.Name));
                structMs.Write(prop.Value);
                Pad();
            }
            foreach (var child in node.Children) WriteNode(child, false);
            W32(FDT_END_NODE);
        }

        WriteNode(tree.Root, true);
        W32(FDT_END);

        int rsvOff = HeaderSize; // already 8-byte aligned
        int rsvSize = (tree.ReserveMap.Count + 1) * 16;
        int structOff = rsvOff + rsvSize;
        int structSize = (int)structMs.Length;
        int stringsOff = structOff + structSize;
        int stringsSize = (int)strings.Length;
        int total = stringsOff + stringsSize + Math.Max(0, options.Padding);
        if (options.MinSize > total) total = options.MinSize;
        total = BigEndian.Align(total, Math.Max(1, options.Align));

        var blob = new byte[total];
        BigEndian.WriteU32(blob, 0, Magic);
        BigEndian.WriteU32(blob, 4, (uint)total);
        BigEndian.WriteU32(blob, 8, (uint)structOff);
        BigEndian.WriteU32(blob, 12, (uint)stringsOff);
        BigEndian.WriteU32(blob, 16, (uint)rsvOff);
        BigEndian.WriteU32(blob, 20, 17);
        BigEndian.WriteU32(blob, 24, 16);
        BigEndian.WriteU32(blob, 28, tree.BootCpuId);
        BigEndian.WriteU32(blob, 32, (uint)stringsSize);
        BigEndian.WriteU32(blob, 36, (uint)structSize);

        int q = rsvOff;
        foreach (var r in tree.ReserveMap)
        {
            BigEndian.WriteU64(blob, q, r.Address);
            BigEndian.WriteU64(blob, q + 8, r.Size);
            q += 16;
        }
        structMs.GetBuffer().AsSpan(0, structSize).CopyTo(blob.AsSpan(structOff));
        strings.GetBuffer().AsSpan(0, stringsSize).CopyTo(blob.AsSpan(stringsOff));
        return blob;
    }
}
