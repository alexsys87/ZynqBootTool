using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Dts;

/// <summary>Result of a DTS compilation.</summary>
public sealed class DtsCompileResult
{
    public FdtTree? Tree { get; init; }
    public List<DtsDiagnostic> Diagnostics { get; init; } = [];
    public bool IsPlugin { get; init; }
    public bool Success => Tree != null && !Diagnostics.Any(d => d.Severity == DtsSeverity.Error);

    /// <summary>Serializes the compiled tree to a DTB blob.</summary>
    public byte[] ToDtb(int padding = 0) =>
        FdtBlob.Write(Tree ?? throw new InvalidOperationException("Compilation failed"), new FdtBlob.WriteOptions { Padding = padding });
}

/// <summary>
/// Device tree source compiler, compatible with dtc syntax: /dts-v1/, /plugin/, /memreserve/,
/// labels, &amp;label and &amp;{/path} references, /bits/, /incbin/, /delete-node/,
/// /delete-property/, /omit-if-no-ref/, expressions, overlays (__fixups__, __local_fixups__)
/// and __symbols__ generation.
/// </summary>
public static class DtsCompiler
{
    public static DtsCompileResult Compile(string source, string? filePath = null, DtsCompileOptions? options = null)
    {
        options ??= new DtsCompileOptions();
        source = DtsPreprocessor.StripBom(source);
        var diags = new List<DtsDiagnostic>();
        string text;
        SourceMap map;
        if (options.Preprocess)
        {
            var pp = new DtsPreprocessor(options, diags);
            pp.Process(source, filePath);
            text = pp.Output;
            map = pp.Map;
        }
        else
        {
            // dtc without cpp: comments and dtc's own /include/ only
            var pp = new DtsPreprocessor(options, diags);
            pp.ProcessIncludesOnly(source, filePath);
            text = pp.Output;
            map = pp.Map;
        }
        map.Attach(text);

        if (diags.Any(d => d.Severity == DtsSeverity.Error))
            return new DtsCompileResult { Diagnostics = diags };

        var parser = new Parser(text, map, options, diags);
        try
        {
            parser.ParseFile();
            var tree = parser.Finish();
            if (diags.Any(d => d.Severity == DtsSeverity.Error))
                return new DtsCompileResult { Diagnostics = diags, IsPlugin = parser.IsPlugin };
            return new DtsCompileResult { Tree = tree, Diagnostics = diags, IsPlugin = parser.IsPlugin };
        }
        catch (DtsSyntaxException ex)
        {
            var (f, l, c) = map.Locate(ex.Position);
            diags.Add(new DtsDiagnostic(DtsSeverity.Error, ex.Message, f, l, c));
            return new DtsCompileResult { Diagnostics = diags };
        }
    }

    /// <summary>
    /// Parses a single property value written in DTS syntax (e.g. <c>&lt;0x1 0x2&gt;, "text"</c>)
    /// without references. Used by the property editor.
    /// </summary>
    public static byte[] ParsePropertyValue(string valueText)
    {
        var src = "/dts-v1/; / { __v__ = " + valueText.Trim().TrimEnd(';') + "; };";
        var r = Compile(src, null, new DtsCompileOptions { Preprocess = false });
        if (!r.Success)
            throw new FormatException(string.Join("\n", r.Diagnostics.Where(d => d.Severity == DtsSeverity.Error).Select(d => d.Message)));
        return r.Tree!.Root.GetProperty("__v__")!.Value;
    }

    // ------------------------------------------------------------------ model

    private abstract class Seg;

    private sealed class BytesSeg(byte[] data) : Seg
    {
        public byte[] Data = data;
    }

    private sealed class RefSeg(string reference, bool isPath, int pos) : Seg
    {
        public readonly string Ref = reference;
        public readonly bool IsPath = isPath;
        public readonly int Pos = pos;
        public uint Phandle = 0xffffffff;
        public bool Resolved;
        public string? PathValue;
        public int FinalOffset;
    }

    private sealed class DProp
    {
        public required string Name;
        public List<Seg> Value = [];
        public List<string> Labels = [];
        public bool Deleted;
        public int Pos;
        public byte[]? Final;

        /// <summary>Made by the compiler (phandle), not parsed: no dtc type markers.</summary>
        public bool Synthetic;

        /// <summary>Labels inside the value ("prop = <1 lbl: 2>"), only checked for duplicates as dtc does.</summary>
        public List<string> ValueLabels = [];
    }

    private sealed class DNode
    {
        public required string Name;
        public DNode? Parent;
        public List<DProp> Props = [];
        public List<DNode> Children = [];
        public List<string> Labels = [];
        public bool Deleted;
        public bool OmitIfNoRef;
        public bool Referenced;
        public bool HadLabels; // dtc keeps deleted labels in the list (affects -@ quirks)
        public uint Phandle;
        public int Pos;

        public IEnumerable<DNode> Live => Children.Where(c => !c.Deleted);
        public IEnumerable<DProp> LiveProps => Props.Where(p => !p.Deleted);

        public string FullPath
        {
            get
            {
                if (Parent == null) return "/";
                var parts = new Stack<string>();
                for (var n = this; n.Parent != null; n = n.Parent) parts.Push(n.Name);
                return "/" + string.Join('/', parts);
            }
        }

        public DNode? Child(string name) => Children.Find(c => c.Name == name);
        public DNode? LiveChild(string name) => Children.Find(c => c.Name == name && !c.Deleted);
    }

    // ------------------------------------------------------------------ parser

    private sealed class Parser(string text, SourceMap map, DtsCompileOptions options, List<DtsDiagnostic> diags)
    {
        private readonly string _s = text;
        private int _p;
        private readonly DNode _root = new() { Name = "" };
        private bool _rootSeen;
        private List<string>? _valueLabels;
        private readonly List<FdtReserveEntry> _reserves = [];
        private int _nextFragment;
        private bool _seenVersion;

        public bool IsPlugin { get; private set; }

        private void Error(int pos, string msg, string? code = null)
        {
            var (f, l, c) = map.Locate(pos);
            diags.Add(new DtsDiagnostic(DtsSeverity.Error, msg, f, l, c) { Code = code });
        }

        private void Warn(int pos, string msg)
        {
            var (f, l, c) = map.Locate(pos);
            diags.Add(new DtsDiagnostic(DtsSeverity.Warning, msg, f, l, c));
        }

        private DtsSyntaxException Syntax(string msg) => new(msg, _p);

        // ---- lexical helpers

        private bool Eof => _p >= _s.Length;
        private char Cur => _p < _s.Length ? _s[_p] : '\0';
        private char At(int o) => _p + o < _s.Length ? _s[_p + o] : '\0';

        private void Ws()
        {
            while (_p < _s.Length)
            {
                char c = _s[_p];
                if (char.IsWhiteSpace(c)) { _p++; continue; }
                if (c == '/' && At(1) == '/')
                {
                    while (_p < _s.Length && _s[_p] != '\n') _p++;
                    continue;
                }
                if (c == '/' && At(1) == '*')
                {
                    int end = _s.IndexOf("*/", _p + 2, StringComparison.Ordinal);
                    _p = end < 0 ? _s.Length : end + 2;
                    continue;
                }
                break;
            }
        }

        private bool TryKeyword(string kw)
        {
            Ws();
            if (string.CompareOrdinal(_s, _p, kw, 0, kw.Length) == 0)
            {
                _p += kw.Length;
                return true;
            }
            return false;
        }

        private void Expect(char c)
        {
            Ws();
            if (Cur != c)
            {
                string got = Eof ? "end of file" : $"'{Cur}'";
                if (c == ';')
                {
                    // report right after the previous token, which is where ';' is missing
                    int q = _p - 1;
                    while (q > 0 && char.IsWhiteSpace(_s[q])) q--;
                    throw new DtsSyntaxException($"Missing ';' (found {got})", q + 1);
                }
                throw Syntax($"Expected '{c}' but found {got}");
            }
            _p++;
        }

        private static bool IsPropNodeChar(char c) =>
            char.IsAsciiLetterOrDigit(c) || c is ',' or '.' or '_' or '+' or '*' or '#' or '?' or '@' or '-';

        private static bool IsLabelStart(char c) => char.IsAsciiLetter(c) || c == '_';
        private static bool IsLabelChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

        private static bool IsValidLabel(string s) => s.Length > 0 && IsLabelStart(s[0]) && s.All(IsLabelChar);

        private string ReadName()
        {
            Ws();
            if (Cur == '\\' && IsPropNodeChar(At(1))) _p++; // "\name" escapes keyword-like names
            int start = _p;
            while (_p < _s.Length && IsPropNodeChar(_s[_p])) _p++;
            return _s[start.._p];
        }

        /// <summary>Reads consecutive "label:" prefixes.</summary>
        private List<string> ReadLabels()
        {
            var labels = new List<string>();
            while (true)
            {
                Ws();
                int save = _p;
                if (!IsLabelStart(Cur)) break;
                int start = _p;
                while (_p < _s.Length && IsLabelChar(_s[_p])) _p++;
                string id = _s[start.._p];
                if (Cur == ':' && At(1) != ':')
                {
                    _p++;
                    labels.Add(id);
                    continue;
                }
                _p = save;
                break;
            }
            return labels;
        }

        private string ReadRef()
        {
            Expect('&');
            if (Cur == '{')
            {
                int end = _s.IndexOf('}', _p);
                if (end < 0) throw Syntax("Unterminated &{path} reference");
                var path = _s[(_p + 1)..end];
                _p = end + 1;
                return path;
            }
            int start = _p;
            while (_p < _s.Length && IsLabelChar(_s[_p])) _p++;
            if (start == _p) throw Syntax("Label name expected after '&'");
            return _s[start.._p];
        }

        // ---- top level

        public void ParseFile()
        {
            while (true)
            {
                Ws();
                if (Eof) break;
                int pos = _p;
                var labels = ReadLabels();
                Ws();
                if (TryKeyword("/dts-v1/"))
                {
                    Expect(';');
                    _seenVersion = true;
                    continue;
                }
                if (TryKeyword("/plugin/"))
                {
                    Expect(';');
                    IsPlugin = true;
                    continue;
                }
                if (TryKeyword("/memreserve/"))
                {
                    ulong addr = ParseIntPrim();
                    ulong size = ParseIntPrim();
                    Expect(';');
                    _reserves.Add(new FdtReserveEntry(addr, size));
                    continue;
                }
                if (TryKeyword("/delete-node/"))
                {
                    Ws();
                    int rp = _p;
                    var r = ReadRef();
                    Expect(';');
                    var n = Lookup(r);
                    if (n == null) Error(rp, $"Label or path {r} not found");
                    else DeleteNode(n);
                    continue;
                }
                if (TryKeyword("/omit-if-no-ref/"))
                {
                    Ws();
                    int rp = _p;
                    var r = ReadRef();
                    Expect(';');
                    var n = Lookup(r);
                    if (n == null) Error(rp, $"Label or path {r} not found");
                    else n.OmitIfNoRef = true;
                    continue;
                }
                if (Cur == '/')
                {
                    if (!_seenVersion && !IsPlugin)
                    {
                        Warn(pos, "Missing /dts-v1/ tag, assuming version 1 syntax");
                        _seenVersion = true;
                    }
                    bool firstRoot = !_rootSeen;
                    if (firstRoot) _root.Pos = _p;
                    _rootSeen = true;
                    _p++;
                    foreach (var l in labels) PrependLabel(_root, l);
                    ParseNodeBody(_root, firstRoot);
                    Expect(';');
                    continue;
                }
                if (Cur == '&')
                {
                    int rp = _p;
                    var r = ReadRef();
                    var target = Lookup(r);
                    if (IsPlugin && r.StartsWith('/')) target = null; // dtc: path references always become fragments
                    if (target != null)
                    {
                        foreach (var l in labels) PrependLabel(target, l);
                        ParseNodeBody(target, fresh: false);
                    }
                    else if (IsPlugin)
                    {
                        if (!r.StartsWith('/') && r.Contains('/'))
                            Error(rp, $"Label-relative reference {r} not supported in plugin");
                        var overlay = new DNode { Name = "__overlay__", Pos = rp };
                        foreach (var l in labels) AddLabel(overlay, l);
                        ParseNodeBody(overlay, fresh: true);
                        AddOrphan(overlay, r, rp);
                    }
                    else
                    {
                        Error(rp, $"Label or path {r} not found");
                        // parse and discard to continue reporting errors
                        ParseNodeBody(new DNode { Name = "__discard__" }, fresh: false);
                    }
                    Expect(';');
                    continue;
                }
                throw Syntax(Eof ? "Unexpected end of file" : $"Unexpected '{Cur}' at top level");
            }
        }

        private void AddOrphan(DNode overlay, string reference, int pos)
        {
            var frag = new DNode { Name = $"fragment@{_nextFragment++}", Parent = _root, Pos = pos };
            DProp p;
            if (reference.StartsWith('/'))
                p = new DProp { Name = "target-path", Value = [new BytesSeg(BigEndian.CString(reference))], Pos = pos };
            else
                p = new DProp { Name = "target", Value = [new RefSeg(reference, false, pos)], Pos = pos };
            frag.Props.Add(p);
            overlay.Parent = frag;
            frag.Children.Add(overlay);
            _root.Children.Add(frag);
        }

        private static void AddLabel(DNode n, string label)
        {
            if (!n.Labels.Contains(label)) n.Labels.Add(label);
        }

        /// <summary>dtc's add_label() prepends; this keeps __symbols__ order identical to dtc.</summary>
        private static void PrependLabel(DNode n, string label)
        {
            if (!n.Labels.Contains(label)) n.Labels.Insert(0, label);
        }

        /// <param name="fresh">
        /// The body defines a new node. dtc reports a name used twice in such a body (duplicate_node_names,
        /// duplicate_property_names); a body that extends an existing node is merged into it instead.
        /// </param>
        private void ParseNodeBody(DNode target, bool fresh)
        {
            Expect('{');
            var bodyProps = new Dictionary<string, int>();
            var bodyNodes = new HashSet<string>();
            while (true)
            {
                Ws();
                if (Eof) throw Syntax("Unexpected end of file inside node (missing '}')");
                if (Cur == '}')
                {
                    _p++;
                    return;
                }
                if (TryKeyword("/delete-property/"))
                {
                    int np = _p;
                    var name = ReadName();
                    if (name.Length == 0) throw Syntax("Property name expected after /delete-property/");
                    Expect(';');
                    var prop = target.Props.Find(x => x.Name == name);
                    bodyProps.Remove(name);
                    if (prop != null) prop.Deleted = true;
                    else Warn(np, $"/delete-property/ {name}: no such property in {target.FullPath}");
                    continue;
                }
                if (TryKeyword("/delete-node/"))
                {
                    Ws();
                    int np = _p;
                    DNode? victim;
                    string what;
                    if (Cur == '&')
                    {
                        what = ReadRef();
                        victim = Lookup(what);
                    }
                    else
                    {
                        what = ReadName();
                        victim = target.LiveChild(what);
                    }
                    Expect(';');
                    if (victim != null) bodyNodes.Remove(victim.Name);
                    if (victim != null) DeleteNode(victim);
                    else Warn(np, $"/delete-node/ {what}: no such node");
                    continue;
                }

                bool omit = false;
                var labels = new List<string>();
                while (true)
                {
                    labels.AddRange(ReadLabels());
                    if (TryKeyword("/omit-if-no-ref/"))
                    {
                        omit = true;
                        continue;
                    }
                    break;
                }

                int pos = _p;
                Ws();
                pos = _p;
                string nm = ReadName();
                if (nm.Length == 0)
                    throw Syntax(Eof ? "Unexpected end of file" : $"Unexpected '{Cur}', expected property or node name");
                Ws();
                if (Cur == '{')
                {
                    if (!bodyNodes.Add(nm) && fresh)
                        Error(pos, $"{(target.Parent == null ? "" : target.FullPath)}/{nm}: Duplicate node name", "duplicate_node_names");
                    var child = target.Child(nm);
                    // a new child's body is built fresh, even inside a body that extends its parent
                    bool newChild = child == null;
                    if (child == null)
                    {
                        child = new DNode { Name = nm, Parent = target, Pos = pos };
                        target.Children.Add(child);
                        foreach (var l in labels) AddLabel(child, l);
                    }
                    else
                    {
                        child.Deleted = false;
                        foreach (var l in labels) PrependLabel(child, l);
                    }
                    if (omit) child.OmitIfNoRef = true;
                    ParseNodeBody(child, newChild);
                    Expect(';');
                }
                else if (Cur == '=')
                {
                    _p++;
                    _valueLabels = [];
                    var value = ParsePropValue();
                    var valueLabels = _valueLabels;
                    _valueLabels = null;
                    Expect(';');
                    if (fresh) DuplicateProp(target, nm, pos, bodyProps);
                    SetProp(target, nm, value, labels, pos).ValueLabels = valueLabels;
                }
                else if (Cur == ';')
                {
                    _p++;
                    if (fresh) DuplicateProp(target, nm, pos, bodyProps);
                    SetProp(target, nm, [], labels, pos).ValueLabels = [];
                }
                else
                {
                    throw Syntax(Eof ? "Unexpected end of file" : $"Unexpected '{Cur}' after '{nm}' (expected '=', ';' or '{{')");
                }
            }
        }

        private void DuplicateProp(DNode target, string name, int pos, Dictionary<string, int> bodyProps)
        {
            // dtc reports it at the first definition
            if (bodyProps.TryGetValue(name, out var first))
                Error(first, $"{target.FullPath}:{name}: Duplicate property name", "duplicate_property_names");
            else
                bodyProps[name] = pos;
        }

        private static DProp SetProp(DNode node, string name, List<Seg> value, List<string> labels, int pos)
        {
            var existing = node.Props.Find(x => x.Name == name);
            if (existing != null)
            {
                existing.Value = value;
                existing.Deleted = false;
                existing.Pos = pos; // dtc: the latest definition is the property's position
                foreach (var l in labels)
                    if (!existing.Labels.Contains(l)) existing.Labels.Add(l);
                return existing;
            }
            var p = new DProp { Name = name, Value = value, Labels = labels, Pos = pos };
            node.Props.Add(p);
            return p;
        }

        private static void DeleteNode(DNode n)
        {
            n.Deleted = true;
            if (n.Labels.Count > 0) n.HadLabels = true;
            n.Labels.Clear();
            foreach (var p in n.Props) p.Deleted = true;
            foreach (var c in n.Children) DeleteNode(c);
        }

        // ---- values

        private List<Seg> ParsePropValue()
        {
            var segs = new List<Seg>();
            while (true)
            {
                _valueLabels?.AddRange(ReadLabels());
                Ws();
                char c = Cur;
                if (c == '"')
                {
                    segs.Add(new BytesSeg(ParseStringLiteral(nulTerminate: true)));
                }
                else if (c == '<')
                {
                    ParseCells(32, segs);
                }
                else if (TryKeyword("/bits/"))
                {
                    int bp = _p;
                    ulong bits = ParseIntPrim();
                    if (bits is not (8 or 16 or 32 or 64))
                    {
                        _p = bp;
                        throw Syntax($"Invalid /bits/ size {bits} (must be 8, 16, 32 or 64)");
                    }
                    Ws();
                    ParseCells((int)bits, segs);
                }
                else if (c == '[')
                {
                    segs.Add(new BytesSeg(ParseByteString()));
                }
                else if (c == '&')
                {
                    int rp = _p;
                    var r = ReadRef();
                    segs.Add(new RefSeg(r, true, rp));
                }
                else if (TryKeyword("/incbin/"))
                {
                    segs.Add(new BytesSeg(ParseIncbin()));
                }
                else if (TryKeyword(DtsDecompiler.OmittedMarker))
                {
                    _p -= DtsDecompiler.OmittedMarker.Length;
                    throw Syntax("This value was left out of a preview and its data is not in the source; it cannot be compiled (export the image as ITS to get a buildable source)");
                }
                else
                {
                    throw Syntax(Eof ? "Unexpected end of file in property value" : $"Unexpected '{c}' in property value");
                }
                _valueLabels?.AddRange(ReadLabels());
                Ws();
                if (Cur == ',')
                {
                    _p++;
                    continue;
                }
                return segs;
            }
        }

        private byte[] ParseStringLiteral(bool nulTerminate)
        {
            Expect('"');
            var ms = new MemoryStream();
            var chunk = new StringBuilder();

            void FlushChunk()
            {
                if (chunk.Length == 0) return;
                var b = Encoding.UTF8.GetBytes(chunk.ToString());
                ms.Write(b);
                chunk.Clear();
            }

            while (true)
            {
                if (Eof || Cur == '\n') throw Syntax("Unterminated string literal");
                char c = Cur;
                if (c == '"')
                {
                    _p++;
                    break;
                }
                if (c == '\\')
                {
                    FlushChunk();
                    int i = _p;
                    int v = ExpressionEvaluator.DecodeEscape(_s, ref i);
                    _p = i;
                    ms.WriteByte((byte)v);
                    continue;
                }
                chunk.Append(c);
                _p++;
            }
            FlushChunk();
            if (nulTerminate) ms.WriteByte(0);
            return ms.ToArray();
        }

        private byte[] ParseByteString()
        {
            Expect('[');
            var ms = new MemoryStream();
            while (true)
            {
                _valueLabels?.AddRange(ReadLabels());
                Ws();
                if (Cur == ']')
                {
                    _p++;
                    break;
                }
                if (!Uri.IsHexDigit(Cur) || !Uri.IsHexDigit(At(1)))
                    throw Syntax(Eof ? "Unterminated byte string" : $"Invalid byte string data near '{Cur}' (expected pairs of hex digits)");
                ms.WriteByte(Convert.ToByte(_s.Substring(_p, 2), 16));
                _p += 2;
            }
            return ms.ToArray();
        }

        private byte[] ParseIncbin()
        {
            Expect('(');
            Ws();
            int sp = _p;
            var nameBytes = ParseStringLiteral(nulTerminate: false);
            string name = Encoding.UTF8.GetString(nameBytes);
            long offset = 0, length = -1;
            Ws();
            if (Cur == ',')
            {
                _p++;
                offset = (long)ParseIntPrim();
                Expect(',');
                length = (long)ParseIntPrim();
            }
            Expect(')');
            var path = options.ResolveFile(name, map.FileAt(sp), angle: false);
            var data = path != null ? options.ReadBinary(path) : null;
            if (data == null)
            {
                Error(sp, $"/incbin/: cannot open file '{name}'");
                return [];
            }
            if (offset < 0 || offset > data.Length)
            {
                Error(sp, $"/incbin/: offset {(ulong)offset} is beyond the end of '{name}'");
                return [];
            }
            if (length < 0) length = data.Length - offset;
            if (length > data.Length - offset)
            {
                Error(sp, $"/incbin/: '{name}' is shorter than requested ({offset}+{length} > {data.Length})");
                length = data.Length - offset;
            }
            return data.AsSpan((int)offset, (int)length).ToArray();
        }

        private void ParseCells(int bits, List<Seg> segs)
        {
            Expect('<');
            var buf = new MemoryStream();

            void Flush()
            {
                if (buf.Length > 0)
                {
                    segs.Add(new BytesSeg(buf.ToArray()));
                    buf.SetLength(0);
                }
            }

            while (true)
            {
                _valueLabels?.AddRange(ReadLabels());
                Ws();
                if (Eof) throw Syntax("Unterminated cell list (missing '>')");
                if (Cur == '>')
                {
                    _p++;
                    break;
                }
                if (Cur == '&')
                {
                    int rp = _p;
                    var r = ReadRef();
                    if (bits != 32)
                    {
                        Error(rp, "References are only allowed in 32-bit cell arrays");
                        continue;
                    }
                    Flush();
                    segs.Add(new RefSeg(r, false, rp));
                    continue;
                }
                int vp = _p;
                ulong v = ParseCellValue();
                if (bits < 64)
                {
                    ulong mask = (1UL << bits) - 1;
                    if (v > mask && (v | mask) != ulong.MaxValue)
                        Warn(vp, $"Value 0x{v:x} truncated to 0x{v & mask:x} (/bits/ {bits})");
                    v &= mask;
                }
                switch (bits)
                {
                    case 8: buf.WriteByte((byte)v); break;
                    case 16: buf.WriteByte((byte)(v >> 8)); buf.WriteByte((byte)v); break;
                    case 32: buf.Write(BigEndian.U32((uint)v)); break;
                    case 64: buf.Write(BigEndian.U64(v)); break;
                }
            }
            Flush();
        }

        private ulong ParseCellValue()
        {
            Ws();
            char c = Cur;
            if (c is '-' or '~' or '!' or '+')
            {
                // lenient: dtc requires parentheses for unary operators
                _p++;
                ulong inner = ParseCellValue();
                return c switch
                {
                    '-' => unchecked(0UL - inner),
                    '~' => ~inner,
                    '!' => inner == 0 ? 1UL : 0UL,
                    _ => inner,
                };
            }
            return ParseIntPrim();
        }

        /// <summary>integer_prim: literal | char literal | '(' expression ')'.</summary>
        private ulong ParseIntPrim()
        {
            Ws();
            int start = _p;
            char c = Cur;
            if (char.IsAsciiDigit(c))
            {
                while (_p < _s.Length && (char.IsAsciiLetterOrDigit(_s[_p]) || _s[_p] == '_')) _p++;
                try
                {
                    return ExpressionEvaluator.ParseNumber(_s[start.._p]);
                }
                catch (FormatException ex)
                {
                    _p = start;
                    throw Syntax(ex.Message);
                }
            }
            if (c == '\'')
            {
                _p++;
                while (_p < _s.Length && _s[_p] != '\'' && _s[_p] != '\n')
                {
                    if (_s[_p] == '\\') _p++;
                    _p++;
                }
                if (Cur != '\'') throw Syntax("Unterminated character literal");
                _p++;
                try
                {
                    return ExpressionEvaluator.ParseCharLiteral(_s[start.._p]);
                }
                catch (FormatException ex)
                {
                    _p = start;
                    throw Syntax(ex.Message);
                }
            }
            if (c == '(')
            {
                int depth = 0;
                while (_p < _s.Length)
                {
                    char ch = _s[_p];
                    if (ch == '\'')
                    {
                        _p++;
                        while (_p < _s.Length && _s[_p] != '\'') { if (_s[_p] == '\\') _p++; _p++; }
                    }
                    else if (ch == '(') depth++;
                    else if (ch == ')' && --depth == 0) { _p++; break; }
                    else if (ch == ';') break;
                    _p++;
                }
                if (depth != 0) throw Syntax("Unbalanced parentheses in expression");
                try
                {
                    return ExpressionEvaluator.Evaluate(_s[start.._p]);
                }
                catch (Exception ex) when (ex is FormatException or DivideByZeroException)
                {
                    _p = start;
                    throw Syntax(ex.Message);
                }
            }
            if (IsLabelStart(c))
            {
                int e = _p;
                while (e < _s.Length && IsLabelChar(_s[e])) e++;
                throw Syntax($"Undefined identifier '{_s[_p..e]}' (missing #include or #define?)");
            }
            throw Syntax(Eof ? "Unexpected end of file, expected a number" : $"Unexpected '{c}', expected a number");
        }

        // ---- semantic phase

        private DNode? Lookup(string reference)
        {
            if (reference.StartsWith('/'))
                return LookupPath(_root, reference);
            int slash = reference.IndexOf('/');
            string label = slash < 0 ? reference : reference[..slash];
            DNode? n = FindLabel(_root, label);
            if (n == null || slash < 0) return n;
            return LookupPath(n, reference[(slash + 1)..]);
        }

        private static DNode? LookupPath(DNode start, string path)
        {
            var n = start;
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                n = n.LiveChild(part);
                if (n == null) return null;
            }
            return n;
        }

        private static DNode? FindLabel(DNode n, string label)
        {
            if (n.Labels.Contains(label)) return n;
            foreach (var c in n.Live)
            {
                var r = FindLabel(c, label);
                if (r != null) return r;
            }
            return null;
        }

        private IEnumerable<DNode> PreOrder(DNode n)
        {
            if (n.Deleted) yield break;
            yield return n;
            foreach (var c in n.Children.ToList())
                foreach (var d in PreOrder(c))
                    yield return d;
        }

        private uint _phandleCounter = 1;
        private HashSet<uint>? _usedPhandles;

        private uint GetPhandle(DNode node)
        {
            if (node.Phandle != 0 && node.Phandle != 0xffffffff) return node.Phandle;
            _usedPhandles ??= new HashSet<uint>(PreOrder(_root).Select(n => n.Phandle));
            while (_usedPhandles.Contains(_phandleCounter)) _phandleCounter++;
            node.Phandle = _phandleCounter;
            _usedPhandles.Add(node.Phandle);
            if (!node.Props.Any(p => !p.Deleted && p.Name == "phandle"))
            {
                var existing = node.Props.Find(p => p.Name == "phandle");
                if (existing != null)
                {
                    existing.Deleted = false;
                    existing.Value = [new BytesSeg(BigEndian.U32(node.Phandle))];
                    existing.Final = null;
                }
                else
                {
                    node.Props.Add(new DProp { Name = "phandle", Value = [new BytesSeg(BigEndian.U32(node.Phandle))], Synthetic = true });
                }
            }
            return node.Phandle;
        }

        private static void Reference(DNode n) => n.Referenced = true;

        public FdtTree Finish()
        {
            if (!_seenVersion && !IsPlugin) Warn(0, "Missing /dts-v1/ tag");

            // redundant "name" properties are dropped (dtc check name_properties)
            foreach (var n in PreOrder(_root))
            {
                var np = n.LiveProps.FirstOrDefault(p => p.Name == "name");
                if (np == null || n.Parent == null) continue;
                var baseName = n.Name.Contains('@') ? n.Name[..n.Name.IndexOf('@')] : n.Name;
                // an incorrect one is reported by the name_properties check
                if (np.Value.Count == 1 && np.Value[0] is BytesSeg nb && nb.Data.AsSpan().SequenceEqual(BigEndian.CString(baseName)))
                    n.Props.Remove(np);
            }

            // boot cpu id: "reg" of the first /cpus child (same as dtc's guess_boot_cpuid)
            uint bootCpu = 0;
            if (_root.LiveChild("cpus") is { } cpus && cpus.Children.Count > 0 &&
                cpus.Children[0].LiveProps.FirstOrDefault(p => p.Name == "reg") is { } reg &&
                reg.Value.Count == 1 && reg.Value[0] is BytesSeg { Data.Length: 4 } regBytes)
                bootCpu = BigEndian.ReadU32(regBytes.Data, 0);

            CheckDuplicateLabels();
            CheckExplicitPhandles();

            var unresolved = false;
            // phandle references
            foreach (var n in PreOrder(_root).ToList())
                foreach (var p in n.LiveProps.ToList())
                    foreach (var r in p.Value.OfType<RefSeg>().Where(r => !r.IsPath))
                    {
                        var target = Lookup(r.Ref);
                        if (target == null)
                        {
                            if (IsPlugin && r.Ref.StartsWith('/'))
                            {
                                // __fixups__ entries are keyed by label; a path cannot be resolved by the loader
                                Error(r.Pos, $"Can't generate fixup for reference to path &{{{r.Ref}}}");
                            }
                            else if (IsPlugin)
                            {
                                unresolved = true;
                                r.Resolved = false;
                                r.Phandle = 0xffffffff;
                            }
                            else
                            {
                                Error(r.Pos, $"{n.FullPath}: Reference to non-existent node or label \"{r.Ref}\"", "phandle_references");
                            }
                            continue;
                        }
                        r.Phandle = GetPhandle(target);
                        r.Resolved = true;
                        Reference(target);
                    }

            // path references
            foreach (var n in PreOrder(_root))
                foreach (var p in n.LiveProps)
                    foreach (var r in p.Value.OfType<RefSeg>().Where(r => r.IsPath))
                    {
                        var target = Lookup(r.Ref);
                        if (target == null)
                        {
                            Error(r.Pos, $"{n.FullPath}: Reference to non-existent node or label \"{r.Ref}\"", "path_references");
                            continue;
                        }
                        r.PathValue = target.FullPath;
                        r.Resolved = true;
                        Reference(target);
                    }

            // /omit-if-no-ref/
            foreach (var n in PreOrder(_root).ToList())
                if (n.OmitIfNoRef && !n.Referenced && !n.Deleted && !(options.GenerateSymbols && n.Labels.Count > 0))
                    DeleteNode(n);

            // finalize values (needed for fixup offsets)
            foreach (var n in PreOrder(_root))
                foreach (var p in n.LiveProps)
                    Finalize(p);

            // dtc's checks run here: references resolved, before __symbols__ and the fixup nodes
            if (options.RunChecks && !diags.Any(d => d.Severity == DtsSeverity.Error))
                RunChecks();

            if (options.GenerateSymbols && PreOrder(_root).Any(n => n.Labels.Count > 0 || n.HadLabels))
            {
                var sym = _root.LiveChild("__symbols__") ?? NewChild(_root, "__symbols__");
                foreach (var n in PreOrder(_root).ToList())
                {
                    if (n.Labels.Count == 0 && !n.HadLabels) continue;
                    foreach (var l in n.Labels)
                    {
                        if (sym.LiveProps.Any(p => p.Name == l))
                        {
                            Warn(n.Pos, $"Label {l} already exists in /__symbols__");
                            continue;
                        }
                        var prop = new DProp { Name = l, Value = [new BytesSeg(BigEndian.CString(n.FullPath))] };
                        Finalize(prop);
                        sym.Props.Add(prop);
                    }
                    GetPhandle(n);
                }
                // phandle properties may have been added
                foreach (var n in PreOrder(_root))
                    foreach (var p in n.LiveProps)
                        p.Final ??= FinalizeAndReturn(p);
            }

            if (IsPlugin)
            {
                if (unresolved)
                {
                    var fx = _root.LiveChild("__fixups__") ?? NewChild(_root, "__fixups__");
                    foreach (var n in PreOrder(_root).ToList())
                        foreach (var p in n.LiveProps.ToList())
                            foreach (var r in p.Value.OfType<RefSeg>().Where(r => !r.IsPath && !r.Resolved))
                            {
                                var entry = BigEndian.CString($"{n.FullPath}:{p.Name}:{r.FinalOffset}");
                                AppendToProp(fx, r.Ref, entry);
                            }
                }
                var anyLocal = PreOrder(_root).Any(n => n.LiveProps.Any(p => p.Value.OfType<RefSeg>().Any(r => !r.IsPath && r.Resolved)));
                if (anyLocal)
                {
                    var lfn = _root.LiveChild("__local_fixups__") ?? NewChild(_root, "__local_fixups__");
                    foreach (var n in PreOrder(_root).ToList())
                        foreach (var p in n.LiveProps.ToList())
                            foreach (var r in p.Value.OfType<RefSeg>().Where(r => !r.IsPath && r.Resolved))
                            {
                                var wn = lfn;
                                var chain = new Stack<DNode>();
                                for (var x = n; x.Parent != null; x = x.Parent) chain.Push(x);
                                foreach (var x in chain) wn = wn.LiveChild(x.Name) ?? NewChild(wn, x.Name);
                                AppendToProp(wn, p.Name, BigEndian.U32((uint)r.FinalOffset));
                            }
                }
            }

            var tree = new FdtTree(ToFdt(_root)) { BootCpuId = bootCpu };
            tree.ReserveMap.AddRange(_reserves);
            return tree;
        }

        /// <summary>
        /// dtc's duplicate_label check: node, property and value labels share one name space. The other owner is
        /// the first node with the label, else the first property, else the first value label (in that order).
        /// </summary>
        private void CheckDuplicateLabels()
        {
            static string Desc(DNode n, DProp? p, bool mark) =>
                $"{(mark ? "value of " : "")}{(p != null ? $"'{p.Name}' in " : "")}{n.FullPath}";
            var nodes = PreOrder(_root).ToList();
            (DNode Node, DProp? Prop, int Mark)? Find(string label)
            {
                foreach (var n in nodes)
                    if (n.Labels.Contains(label)) return (n, null, -1);
                foreach (var n in nodes)
                    foreach (var p in n.LiveProps)
                        if (p.Labels.Contains(label)) return (n, p, -1);
                foreach (var n in nodes)
                    foreach (var p in n.LiveProps)
                        if (p.ValueLabels.IndexOf(label) is var i and >= 0) return (n, p, i);
                return null;
            }
            void Check(string label, DNode node, DProp? prop, int mark)
            {
                if (Find(label) is not { } other) return;
                if (other.Node != node || other.Prop != prop || other.Mark != mark)
                    Error(node.Pos, $"{node.FullPath}: Duplicate label '{label}' on {Desc(node, prop, mark >= 0)} and {Desc(other.Node, other.Prop, other.Mark >= 0)}", "duplicate_label");
            }
            foreach (var n in nodes)
            {
                foreach (var l in n.Labels) Check(l, n, null, -1);
                foreach (var p in n.LiveProps)
                {
                    foreach (var l in p.Labels) Check(l, n, p, -1);
                    for (int i = 0; i < p.ValueLabels.Count; i++) Check(p.ValueLabels[i], n, p, i);
                }
            }
        }

        /// <summary>dtc's explicit_phandles check: "phandle" / "linux,phandle" values set by the source.</summary>
        private void CheckExplicitPhandles()
        {
            foreach (var n in PreOrder(_root))
            {
                uint PhandleProp(string name)
                {
                    var prop = n.LiveProps.FirstOrDefault(p => p.Name == name);
                    if (prop == null) return 0;
                    int length = prop.Value.Sum(seg => seg switch
                    {
                        BytesSeg b => b.Data.Length,
                        RefSeg { IsPath: true } r => (Lookup(r.Ref)?.FullPath.Length ?? 0) + 1,
                        _ => 4,
                    });
                    if (length != 4)
                    {
                        Error(prop.Pos, $"{n.FullPath}:{name}: bad length ({length}) {name} property", "explicit_phandles");
                        return 0;
                    }
                    if (prop.Value.OfType<RefSeg>().FirstOrDefault(r => !r.IsPath) is { } self)
                    {
                        // "phandle = <&this-node>" asks for a phandle; any other node is nonsense
                        if (Lookup(self.Ref) != n) Error(n.Pos, $"{n.FullPath}: {name} is a reference to another node", "explicit_phandles");
                        return 0;
                    }
                    var bytes = prop.Value.OfType<BytesSeg>().SelectMany(b => b.Data).ToArray();
                    uint v = BigEndian.ReadU32(bytes, 0);
                    if (v == 0 || v == 0xffffffff)
                    {
                        Error(prop.Pos, $"{n.FullPath}:{name}: bad value (0x{v:x}) in {name} property", "explicit_phandles");
                        return 0;
                    }
                    return v;
                }
                uint phandle = PhandleProp("phandle");
                uint linux = PhandleProp("linux,phandle");
                if (phandle == 0 && linux == 0) continue;
                if (linux != 0 && phandle != 0 && phandle != linux)
                    Error(n.Pos, $"{n.FullPath}: mismatching 'phandle' and 'linux,phandle' properties", "explicit_phandles");
                if (linux != 0 && phandle == 0) phandle = linux;
                var other = PreOrder(_root).FirstOrDefault(o => o.Phandle == phandle);
                if (other != null && other != n)
                {
                    Error(n.Pos, $"{n.FullPath}: duplicated phandle 0x{phandle:x} (seen before at {other.FullPath})", "explicit_phandles");
                    continue;
                }
                n.Phandle = phandle;
            }
        }

        private void RunChecks()
        {
            var nodes = new Dictionary<DtsChecks.CheckNode, DNode>();
            var props = new Dictionary<DtsChecks.CheckProp, DProp>();
            DtsChecks.CheckNode Build(DNode n, DtsChecks.CheckNode? parent)
            {
                var first = n.Children.FirstOrDefault();
                var c = new DtsChecks.CheckNode { Name = n.Name, Parent = parent, AnyChildren = first != null, FirstChildName = first?.Name };
                nodes[c] = n;
                foreach (var p in n.LiveProps)
                {
                    var cp = new DtsChecks.CheckProp
                    {
                        Name = p.Name,
                        Value = p.Final ?? FinalizeAndReturn(p),
                        HasMarkers = !p.Synthetic && p.Value.Count > 0,
                        PhandleRefs = p.Value.OfType<RefSeg>().Where(x => !x.IsPath).Select(x => x.FinalOffset).ToHashSet(),
                    };
                    props[cp] = p;
                    c.Props.Add(cp);
                }
                foreach (var ch in n.Live) c.Children.Add(Build(ch, c));
                return c;
            }
            var root = Build(_root, null);
            foreach (var f in DtsChecks.Run(root, IsPlugin, options.CheckOptions))
            {
                int pos = f.Prop != null && props.TryGetValue(f.Prop, out var dp) ? dp.Pos
                    : f.Node != null && nodes.TryGetValue(f.Node, out var dn) ? dn.Pos
                    : _root.Pos;
                var (file, line, col) = map.Locate(pos);
                diags.Add(new DtsDiagnostic(f.Message.Severity, f.Message.Message, file, line, col) { Code = f.Message.Check });
            }
        }

        private static DNode NewChild(DNode parent, string name)
        {
            var existing = parent.Child(name);
            if (existing != null)
            {
                existing.Deleted = false;
                return existing;
            }
            var n = new DNode { Name = name, Parent = parent };
            parent.Children.Add(n);
            return n;
        }

        private static void AppendToProp(DNode n, string name, byte[] data)
        {
            var p = n.LiveProps.FirstOrDefault(x => x.Name == name);
            if (p == null)
            {
                p = new DProp { Name = name, Value = [new BytesSeg(data)] };
                n.Props.Add(p);
                p.Final = data;
                return;
            }
            var combined = (p.Final ?? []).Concat(data).ToArray();
            p.Value = [new BytesSeg(combined)];
            p.Final = combined;
        }

        private static byte[] FinalizeAndReturn(DProp p)
        {
            Finalize(p);
            return p.Final!;
        }

        private static void Finalize(DProp p)
        {
            var ms = new MemoryStream();
            foreach (var seg in p.Value)
            {
                switch (seg)
                {
                    case BytesSeg b:
                        ms.Write(b.Data);
                        break;
                    case RefSeg { IsPath: true } r:
                        r.FinalOffset = (int)ms.Length;
                        ms.Write(BigEndian.CString(r.PathValue ?? ""));
                        break;
                    case RefSeg r:
                        r.FinalOffset = (int)ms.Length;
                        ms.Write(BigEndian.U32(r.Phandle));
                        break;
                }
            }
            p.Final = ms.ToArray();
        }

        private static FdtNode ToFdt(DNode n)
        {
            var f = new FdtNode(n.Name);
            f.Labels.AddRange(n.Labels);
            foreach (var p in n.LiveProps)
            {
                var fp = new FdtProperty(p.Name, p.Final ?? FinalizeAndReturn(p));
                fp.Labels.AddRange(p.Labels);
                f.Properties.Add(fp);
            }
            foreach (var c in n.Live)
            {
                var fc = ToFdt(c);
                f.AddChild(fc);
            }
            return f;
        }
    }
}
