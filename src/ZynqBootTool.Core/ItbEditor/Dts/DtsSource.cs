namespace ItbEditor.Core.Dts;

/// <summary>A range of text: start offset and length.</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;

    public bool Contains(int offset) => offset >= Start && offset < End;

    /// <summary>The offset is inside or right after the span (where a caret after a word still belongs to it).</summary>
    public bool Touches(int offset) => offset >= Start && offset <= End;
}

public enum DtsTokenType
{
    Comment,
    String,
    CharLiteral,

    /// <summary>A whole preprocessor line (#include, #define, #if ...), continuation lines included.</summary>
    Directive,

    /// <summary>/dts-v1/, /plugin/, /delete-node/, ...</summary>
    Keyword,

    /// <summary>"name:" (the span includes the colon).</summary>
    Label,

    /// <summary>"&amp;label" or "&amp;{/path}".</summary>
    Reference,

    /// <summary>Names, numbers and macro names.</summary>
    Word,

    /// <summary>Brackets, '=', ';', ',', operators.</summary>
    Punct,
}

public readonly record struct DtsSourceToken(DtsTokenType Type, int Start, int Length)
{
    public int End => Start + Length;
    public TextSpan Span => new(Start, Length);
}

public enum DtsNodeKind
{
    /// <summary>"/ { ... };"</summary>
    Root,

    /// <summary>"name { ... };" inside another node.</summary>
    Node,

    /// <summary>"&amp;label { ... };": extends the node with that label.</summary>
    LabelOverride,

    /// <summary>"&amp;{/path} { ... };"</summary>
    PathOverride,
}

/// <summary>A label definition "name:" on a node or a property.</summary>
public sealed record DtsLabelDefinition(string Name, TextSpan Span, DtsSourceNode Node, DtsSourceProperty? Property);

public enum DtsReferenceRole
{
    /// <summary>In a property value: &lt;&amp;label&gt; or &amp;{/path}.</summary>
    Value,

    /// <summary>"&amp;label { ... }" at top level.</summary>
    Override,

    /// <summary>"/delete-node/ &amp;label;"</summary>
    Delete,

    /// <summary>"/omit-if-no-ref/ &amp;label;"</summary>
    OmitIfNoRef,
}

/// <summary>A reference: <see cref="Target"/> is the label, or the path for &amp;{/path}.</summary>
public sealed record DtsReference(string Target, bool IsPath, TextSpan Span, DtsReferenceRole Role, DtsSourceNode? Node, DtsSourceProperty? Property);

/// <summary>#include "file", #include &lt;file&gt; or /include/ "file". <see cref="PathSpan"/> excludes the quotes.</summary>
public sealed record DtsInclude(string Path, bool Angle, bool IsDtcInclude, TextSpan PathSpan, TextSpan Span);

/// <summary>#define NAME[(params)] value.</summary>
public sealed record DtsMacro(string Name, string? Parameters, string Value, TextSpan NameSpan);

public sealed class DtsSourceProperty
{
    public required string Name { get; init; }
    public required TextSpan NameSpan { get; init; }
    public required DtsSourceNode Node { get; init; }
    public List<DtsLabelDefinition> Labels { get; } = [];

    /// <summary>First character of the statement (its first label or the name).</summary>
    public int Start { get; internal set; }

    /// <summary>Offset after '=', or -1 for "name;".</summary>
    public int ValueStart { get; internal set; } = -1;

    /// <summary>End of the statement (after ';', or where it stopped without one).</summary>
    public int End { get; internal set; }

    /// <summary>Offset of the ';' or -1.</summary>
    public int Semicolon { get; internal set; } = -1;

    public bool HasValue => ValueStart >= 0;

    public override string ToString() => Name;
}

public sealed class DtsSourceNode
{
    public required string Name { get; init; }
    public required DtsNodeKind Kind { get; init; }

    /// <summary>The label or path of an override (&amp;label / &amp;{/path}).</summary>
    public string? Reference { get; init; }

    /// <summary>The node name, "/" or the reference token.</summary>
    public required TextSpan NameSpan { get; init; }

    public DtsSourceNode? Parent { get; init; }

    /// <summary>The source the node belongs to.</summary>
    public required DtsSourceModel Model { get; init; }

    public List<DtsSourceNode> Children { get; } = [];
    public List<DtsSourceProperty> Properties { get; } = [];
    public List<DtsLabelDefinition> Labels { get; } = [];

    /// <summary>First character of the statement (labels, /omit-if-no-ref/ or the name).</summary>
    public int Start { get; internal set; }

    public int OpenBrace { get; internal set; } = -1;

    /// <summary>Offset of the closing '}', or -1 when the source ends first.</summary>
    public int CloseBrace { get; internal set; } = -1;

    /// <summary>End of the statement (after "};"), or the end of the text.</summary>
    public int End { get; internal set; }

    public bool OmitIfNoRef { get; internal set; }

    public bool IsOverride => Kind is DtsNodeKind.LabelOverride or DtsNodeKind.PathOverride;

    /// <summary>Base name without the unit address.</summary>
    public string BaseName => Name.IndexOf('@') is var i and >= 0 ? Name[..i] : Name;

    public string UnitAddress => Name.IndexOf('@') is var i and >= 0 ? Name[(i + 1)..] : "";

    /// <summary>The body contains the offset (between the braces).</summary>
    public bool BodyContains(int offset) => OpenBrace >= 0 && offset > OpenBrace && (CloseBrace < 0 || offset <= CloseBrace);

    /// <summary>
    /// Path within the source: "/a/b" for nodes under the root, "&amp;label/b" under an override (see
    /// <see cref="DtsSymbolIndex.ResolvePath"/> for the full path).
    /// </summary>
    public string SourcePath
    {
        get
        {
            if (Kind == DtsNodeKind.Root) return "/";
            if (Kind == DtsNodeKind.LabelOverride) return "&" + Reference;
            if (Kind == DtsNodeKind.PathOverride) return Reference!;
            if (Parent == null) return Name; // a node at the top of a file that is included inside a node
            var parent = Parent.SourcePath;
            return parent.EndsWith('/') ? parent + Name : parent + "/" + Name;
        }
    }

    public IEnumerable<DtsSourceNode> DescendantsAndSelf()
    {
        yield return this;
        foreach (var c in Children)
            foreach (var d in c.DescendantsAndSelf())
                yield return d;
    }

    public override string ToString() => SourcePath;
}

/// <summary>A region the editor can fold: a node body or a comment over several lines.</summary>
public sealed record DtsFoldRegion(int Start, int End, string Placeholder, bool IsComment);

/// <summary>
/// The structure of a device tree source as written: nodes, properties, labels, references, includes and
/// macros with their positions. The parser does not give up on errors (the text in an editor is often
/// incomplete): it skips to the next ';' or '}' and goes on.
/// </summary>
public sealed class DtsSourceModel
{
    private DtsSourceModel(string text, List<DtsSourceToken> tokens)
    {
        Text = text;
        Tokens = tokens;
    }

    public string Text { get; }
    public IReadOnlyList<DtsSourceToken> Tokens { get; }

    /// <summary>Top-level statements with a body: root nodes and overrides, in source order.</summary>
    public List<DtsSourceNode> TopNodes { get; } = [];

    public List<DtsLabelDefinition> Labels { get; } = [];
    public List<DtsReference> References { get; } = [];
    public List<DtsInclude> Includes { get; } = [];
    public List<DtsMacro> Macros { get; } = [];
    public List<DtsFoldRegion> FoldRegions { get; } = [];

    public bool IsPlugin { get; private set; }
    public bool HasVersionTag { get; private set; }

    /// <summary>Open bracket offset → close bracket offset and back (for (), [], {}, &lt;&gt;).</summary>
    public Dictionary<int, int> BracketPairs { get; } = [];

    public IEnumerable<DtsSourceNode> AllNodes => TopNodes.SelectMany(n => n.DescendantsAndSelf());

    public IEnumerable<DtsSourceProperty> AllProperties => AllNodes.SelectMany(n => n.Properties);

    // ------------------------------------------------------------------ queries

    /// <summary>The token containing the offset, or the one ending right at it.</summary>
    public DtsSourceToken? TokenAt(int offset, bool touching = true)
    {
        int lo = 0, hi = Tokens.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            var t = Tokens[mid];
            if (offset < t.Start) hi = mid - 1;
            else if (offset >= t.End) lo = mid + 1;
            else return t;
        }
        // lo is the first token after the offset; the one before may end right at it
        if (touching && lo - 1 >= 0 && Tokens[lo - 1].End == offset) return Tokens[lo - 1];
        return null;
    }

    public string TokenText(DtsSourceToken t) => Text.Substring(t.Start, t.Length);

    /// <summary>The innermost node whose body contains the offset.</summary>
    public DtsSourceNode? NodeAt(int offset)
    {
        DtsSourceNode? found = null;
        var level = TopNodes;
        while (true)
        {
            var next = level.FirstOrDefault(n => n.BodyContains(offset));
            if (next == null) return found;
            found = next;
            level = next.Children;
        }
    }

    /// <summary>The node whose statement (name or body) covers the offset: for the outline's "current node".</summary>
    public DtsSourceNode? EnclosingNode(int offset)
    {
        DtsSourceNode? found = null;
        var level = TopNodes;
        while (true)
        {
            var next = level.FirstOrDefault(n => offset >= n.Start && offset < Math.Max(n.End, n.Start + 1));
            if (next == null) return found;
            found = next;
            level = next.Children;
        }
    }

    /// <summary>The property whose statement contains the offset.</summary>
    public DtsSourceProperty? PropertyAt(int offset)
    {
        var node = NodeAt(offset);
        return node?.Properties.FirstOrDefault(p => offset >= p.Start && offset <= p.End);
    }

    public DtsReference? ReferenceAt(int offset) => References.FirstOrDefault(r => r.Span.Touches(offset));

    public DtsLabelDefinition? LabelAt(int offset) => Labels.FirstOrDefault(l => l.Span.Touches(offset) && offset < l.Span.End);

    public DtsInclude? IncludeAt(int offset) => Includes.FirstOrDefault(i => i.Span.Touches(offset));

    /// <summary>The bracket at or right before the offset and its partner, or null.</summary>
    public (int Bracket, int Match)? MatchingBracket(int offset)
    {
        if (BracketPairs.TryGetValue(offset, out var m)) return (offset, m);
        if (offset > 0 && BracketPairs.TryGetValue(offset - 1, out m)) return (offset - 1, m);
        return null;
    }

    /// <summary>1-based line and column of an offset.</summary>
    public (int Line, int Column) LineColumn(int offset) => LineColumn(Text, offset);

    public static (int Line, int Column) LineColumn(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        int line = 1, lineStart = 0;
        for (int i = 0; i < offset; i++)
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        return (line, offset - lineStart + 1);
    }

    // ------------------------------------------------------------------ parsing

    public static DtsSourceModel Parse(string text)
    {
        var model = new DtsSourceModel(text, DtsLexer.Tokenize(text));
        new Parser(model).Run();
        model.MatchBrackets();
        model.BuildFolds();
        return model;
    }

    private void MatchBrackets()
    {
        var stack = new Stack<(char Close, int Offset)>();
        foreach (var t in Tokens)
        {
            if (t.Type != DtsTokenType.Punct || t.Length != 1) continue;
            char c = Text[t.Start];
            char close = c switch { '{' => '}', '[' => ']', '(' => ')', '<' => '>', _ => '\0' };
            if (close != '\0')
            {
                // '<' and '>' inside parentheses are operators
                if (c == '<' && stack.Count > 0 && stack.Peek().Close == ')') continue;
                stack.Push((close, t.Start));
                continue;
            }
            if (c is not ('}' or ']' or ')' or '>')) continue;
            if (c == '>' && (stack.Count == 0 || stack.Peek().Close != '>')) continue; // an operator
            // pop up to the matching opener; unbalanced inner brackets are left unmatched
            if (!stack.Any(s => s.Close == c)) continue;
            while (stack.Count > 0)
            {
                var top = stack.Pop();
                if (top.Close != c) continue;
                BracketPairs[top.Offset] = t.Start;
                BracketPairs[t.Start] = top.Offset;
                break;
            }
        }
    }

    private void BuildFolds()
    {
        foreach (var n in AllNodes)
        {
            if (n.OpenBrace < 0 || n.CloseBrace < 0) continue;
            if (!SpansLines(n.OpenBrace, n.CloseBrace)) continue;
            FoldRegions.Add(new DtsFoldRegion(n.OpenBrace, n.CloseBrace + 1, "{…}", false));
        }
        foreach (var t in Tokens)
        {
            if (t.Type != DtsTokenType.Comment || t.Length < 4 || Text[t.Start + 1] != '*') continue;
            if (!SpansLines(t.Start, t.End - 1)) continue;
            FoldRegions.Add(new DtsFoldRegion(t.Start, t.End, "/*…*/", true));
        }
        FoldRegions.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    private bool SpansLines(int from, int to)
    {
        int i = Text.IndexOf('\n', from);
        return i >= 0 && i < to;
    }

    // ------------------------------------------------------------------ parser

    private sealed class Parser(DtsSourceModel m)
    {
        private readonly List<DtsSourceToken> _t = m.Tokens.Where(t => t.Type is not (DtsTokenType.Comment or DtsTokenType.Directive)).ToList();
        private int _i;

        private bool Eof => _i >= _t.Count;
        private DtsSourceToken Cur => _t[_i];
        private string Txt(DtsSourceToken t) => m.Text.Substring(t.Start, t.Length);
        private bool IsPunct(char c) => !Eof && Cur.Type == DtsTokenType.Punct && Cur.Length == 1 && m.Text[Cur.Start] == c;
        private bool IsKeyword(string k) => !Eof && Cur.Type == DtsTokenType.Keyword && Txt(Cur) == k;

        public void Run()
        {
            CollectDirectives();
            while (!Eof) TopLevel();
        }

        private void CollectDirectives()
        {
            foreach (var t in m.Tokens.Where(t => t.Type == DtsTokenType.Directive))
            {
                var line = m.Text.Substring(t.Start, t.Length);
                int p = 1;
                while (p < line.Length && line[p] is ' ' or '\t') p++;
                int ws = p;
                while (p < line.Length && char.IsAsciiLetter(line[p]) || p < line.Length && line[p] == '_') p++;
                var name = line[ws..p];
                while (p < line.Length && line[p] is ' ' or '\t') p++;
                if (name is "include" or "include_next")
                {
                    if (p < line.Length && line[p] is '"' or '<')
                    {
                        char close = line[p] == '"' ? '"' : '>';
                        int end = line.IndexOf(close, p + 1);
                        if (end < 0) end = line.Length;
                        m.Includes.Add(new DtsInclude(line[(p + 1)..end], close == '>', false,
                            new TextSpan(t.Start + p + 1, end - p - 1), new TextSpan(t.Start + p, Math.Min(end + 1, line.Length) - p)));
                    }
                }
                else if (name == "define")
                {
                    int ns = p;
                    while (p < line.Length && (char.IsAsciiLetterOrDigit(line[p]) || line[p] == '_')) p++;
                    if (p == ns) continue;
                    var macro = line[ns..p];
                    string? parameters = null;
                    if (p < line.Length && line[p] == '(')
                    {
                        int close = line.IndexOf(')', p);
                        if (close < 0) close = line.Length - 1;
                        parameters = line[(p + 1)..close];
                        p = close + 1;
                    }
                    var value = line[Math.Min(p, line.Length)..].Replace("\\\r\n", " ").Replace("\\\n", " ").Trim();
                    int cmt = value.IndexOf("//", StringComparison.Ordinal);
                    if (cmt >= 0) value = value[..cmt].TrimEnd();
                    m.Macros.Add(new DtsMacro(macro, parameters, value, new TextSpan(t.Start + ns, macro.Length)));
                }
            }
        }

        private void Next() => _i++;

        /// <summary>Skips to the next ';' (consumed) or '}' (left for the caller), at bracket depth 0.</summary>
        private void Recover()
        {
            int depth = 0;
            while (!Eof)
            {
                if (Cur.Type == DtsTokenType.Punct && Cur.Length == 1)
                {
                    char c = m.Text[Cur.Start];
                    if (c is '<' or '[' or '(') depth++;
                    else if (c is '>' or ']' or ')') depth = Math.Max(0, depth - 1);
                    else if (c == ';' && depth == 0)
                    {
                        Next();
                        return;
                    }
                    else if (c is '}' or '{' && depth == 0) return;
                }
                Next();
            }
        }

        private void ExpectSemicolon()
        {
            if (IsPunct(';')) Next();
        }

        private List<DtsSourceToken> ReadLabels()
        {
            var labels = new List<DtsSourceToken>();
            while (!Eof && Cur.Type == DtsTokenType.Label)
            {
                labels.Add(Cur);
                Next();
            }
            return labels;
        }

        private void TopLevel()
        {
            int start = Cur.Start;
            if (IsKeyword("/dts-v1/"))
            {
                m.HasVersionTag = true;
                Next();
                ExpectSemicolon();
                return;
            }
            if (IsKeyword("/plugin/"))
            {
                m.IsPlugin = true;
                Next();
                ExpectSemicolon();
                return;
            }
            if (IsKeyword("/memreserve/"))
            {
                Next();
                Recover();
                return;
            }
            if (IsKeyword("/include/"))
            {
                var kw = Cur;
                Next();
                if (!Eof && Cur.Type == DtsTokenType.String) AddDtcInclude(kw, Cur);
                if (!Eof && Cur.Type == DtsTokenType.String) Next();
                return;
            }
            if (IsKeyword("/delete-node/") || IsKeyword("/omit-if-no-ref/"))
            {
                bool delete = Txt(Cur) == "/delete-node/";
                Next();
                if (!Eof && Cur.Type == DtsTokenType.Reference)
                {
                    AddReference(Cur, delete ? DtsReferenceRole.Delete : DtsReferenceRole.OmitIfNoRef, null, null);
                    Next();
                }
                Recover();
                return;
            }

            var labels = ReadLabels();
            bool omit = false;
            if (IsKeyword("/omit-if-no-ref/"))
            {
                omit = true;
                Next();
            }
            if (Eof) return;
            if (IsPunct('/'))
            {
                var nameTok = Cur;
                Next();
                if (IsPunct('{'))
                {
                    var root = new DtsSourceNode { Name = "/", Kind = DtsNodeKind.Root, NameSpan = nameTok.Span, Start = start, Model = m };
                    AddNodeLabels(root, labels);
                    m.TopNodes.Add(root);
                    Body(root);
                    return;
                }
                Recover();
                return;
            }
            if (Cur.Type == DtsTokenType.Reference)
            {
                var refTok = Cur;
                var (target, isPath) = RefTarget(refTok);
                Next();
                if (IsPunct('{'))
                {
                    var node = new DtsSourceNode
                    {
                        Name = Txt(refTok),
                        Kind = isPath ? DtsNodeKind.PathOverride : DtsNodeKind.LabelOverride,
                        Reference = target,
                        NameSpan = refTok.Span,
                        Start = start,
                        OmitIfNoRef = omit,
                        Model = m,
                    };
                    AddNodeLabels(node, labels);
                    AddReference(refTok, DtsReferenceRole.Override, node, null);
                    m.TopNodes.Add(node);
                    Body(node);
                    return;
                }
                AddReference(refTok, DtsReferenceRole.Value, null, null);
                Recover();
                return;
            }
            // "name { ... };" at the top: a file that is included inside a node (#include in a node body)
            if (Cur.Type == DtsTokenType.Word && _i + 1 < _t.Count && _t[_i + 1] is { Type: DtsTokenType.Punct, Length: 1 } nb && m.Text[nb.Start] == '{')
            {
                var nameTok = Cur;
                Next();
                var node = new DtsSourceNode { Name = Txt(nameTok), Kind = DtsNodeKind.Node, NameSpan = nameTok.Span, Start = start, OmitIfNoRef = omit, Model = m };
                AddNodeLabels(node, labels);
                m.TopNodes.Add(node);
                Body(node);
                return;
            }
            // anything else at top level: skip the statement
            if (IsPunct('}'))
            {
                Next();
                return;
            }
            Recover();
            if (!Eof && IsPunct('{'))
            {
                // a body without a known owner: parse it as a detached node
                var orphan = new DtsSourceNode { Name = "?", Kind = DtsNodeKind.Node, NameSpan = new TextSpan(Cur.Start, 1), Start = start, Model = m };
                Body(orphan);
            }
        }

        private void AddDtcInclude(DtsSourceToken kw, DtsSourceToken str)
        {
            var s = Txt(str);
            var path = s.Length >= 2 && s[^1] == '"' ? s[1..^1] : s[1..];
            m.Includes.Add(new DtsInclude(path, false, true, new TextSpan(str.Start + 1, path.Length), new TextSpan(kw.Start, str.End - kw.Start)));
        }

        private (string Target, bool IsPath) RefTarget(DtsSourceToken t)
        {
            var s = Txt(t);
            if (s.StartsWith("&{", StringComparison.Ordinal))
                return (s.EndsWith('}') ? s[2..^1] : s[2..], true);
            return (s[1..], false);
        }

        private void AddReference(DtsSourceToken t, DtsReferenceRole role, DtsSourceNode? node, DtsSourceProperty? prop)
        {
            var (target, isPath) = RefTarget(t);
            if (target.Length == 0) return;
            m.References.Add(new DtsReference(target, isPath, t.Span, role, node, prop));
        }

        private void AddNodeLabels(DtsSourceNode node, List<DtsSourceToken> labels)
        {
            foreach (var l in labels)
            {
                var def = new DtsLabelDefinition(Txt(l)[..^1], new TextSpan(l.Start, l.Length - 1), node, null);
                node.Labels.Add(def);
                m.Labels.Add(def);
            }
        }

        /// <summary>Parses "{ ... }" and an optional ';'. The current token is '{'.</summary>
        private void Body(DtsSourceNode node)
        {
            node.OpenBrace = Cur.Start;
            Next();
            while (!Eof)
            {
                if (IsPunct('}'))
                {
                    node.CloseBrace = Cur.Start;
                    Next();
                    node.End = node.CloseBrace + 1;
                    if (IsPunct(';'))
                    {
                        node.End = Cur.End;
                        Next();
                    }
                    return;
                }
                Statement(node);
            }
            node.End = m.Text.Length;
        }

        private void Statement(DtsSourceNode node)
        {
            int start = Cur.Start;
            if (IsKeyword("/include/"))
            {
                // dtc's include inside a node: the file's statements belong to this node
                var kw = Cur;
                Next();
                if (!Eof && Cur.Type == DtsTokenType.String)
                {
                    AddDtcInclude(kw, Cur);
                    Next();
                }
                return;
            }
            if (IsKeyword("/delete-property/"))
            {
                Next();
                Recover();
                return;
            }
            if (IsKeyword("/delete-node/"))
            {
                Next();
                if (!Eof && Cur.Type == DtsTokenType.Reference)
                {
                    AddReference(Cur, DtsReferenceRole.Delete, node, null);
                    Next();
                }
                Recover();
                return;
            }
            var labels = ReadLabels();
            bool omit = false;
            if (IsKeyword("/omit-if-no-ref/"))
            {
                omit = true;
                Next();
                labels.AddRange(ReadLabels());
            }
            if (Eof) return;
            if (Cur.Type != DtsTokenType.Word)
            {
                if (IsPunct('}')) return;
                if (IsPunct('{'))
                {
                    // a body without a name: keep its contents in the outline
                    var anon = new DtsSourceNode { Name = "?", Kind = DtsNodeKind.Node, Parent = node, NameSpan = new TextSpan(Cur.Start, 1), Start = start, Model = m };
                    node.Children.Add(anon);
                    Body(anon);
                    return;
                }
                Recover();
                return;
            }
            var nameTok = Cur;
            Next();
            if (IsPunct('{'))
            {
                var child = new DtsSourceNode { Name = Txt(nameTok), Kind = DtsNodeKind.Node, Parent = node, NameSpan = nameTok.Span, Start = start, OmitIfNoRef = omit, Model = m };
                AddNodeLabels(child, labels);
                node.Children.Add(child);
                Body(child);
                return;
            }
            var prop = new DtsSourceProperty { Name = Txt(nameTok), NameSpan = nameTok.Span, Node = node, Start = start };
            foreach (var l in labels)
            {
                var def = new DtsLabelDefinition(Txt(l)[..^1], new TextSpan(l.Start, l.Length - 1), node, prop);
                prop.Labels.Add(def);
                m.Labels.Add(def);
            }
            node.Properties.Add(prop);
            if (IsPunct(';'))
            {
                prop.Semicolon = Cur.Start;
                prop.End = Cur.End;
                Next();
                return;
            }
            if (IsPunct('='))
            {
                prop.ValueStart = Cur.End;
                Next();
                Value(prop);
                return;
            }
            // a name without '=' or ';' (typing in progress): the statement ends here
            prop.End = nameTok.End;
        }

        private void Value(DtsSourceProperty prop)
        {
            int depth = 0;
            int lastEnd = prop.ValueStart;
            while (!Eof)
            {
                var t = Cur;
                if (t.Type == DtsTokenType.Punct && t.Length == 1)
                {
                    char c = m.Text[t.Start];
                    if (c is '<' or '[' or '(') depth++;
                    else if (c is '>' or ']' or ')') depth = Math.Max(0, depth - 1);
                    else if (c == ';' && depth == 0)
                    {
                        prop.Semicolon = t.Start;
                        prop.End = t.End;
                        Next();
                        return;
                    }
                    else if (c is '}' or '{')
                    {
                        // a missing ';': the property ends before the brace
                        prop.End = lastEnd;
                        return;
                    }
                }
                else if (t.Type == DtsTokenType.Reference)
                {
                    AddReference(t, DtsReferenceRole.Value, prop.Node, prop);
                }
                else if (t.Type == DtsTokenType.Label)
                {
                    // a label inside a value ("prop = <1 lbl: 2>")
                    var def = new DtsLabelDefinition(Txt(t)[..^1], new TextSpan(t.Start, t.Length - 1), prop.Node, prop);
                    prop.Labels.Add(def);
                    m.Labels.Add(def);
                }
                else if (depth == 0 && t.Type == DtsTokenType.Word && LooksLikeStatementStart())
                {
                    // "a = <1>\n b = <2>;": a missing ';' before the next statement on another line
                    prop.End = lastEnd;
                    return;
                }
                lastEnd = t.End;
                Next();
            }
            prop.End = m.Text.Length;
        }

        /// <summary>A word at the start of a line followed by '=', '{' or ';' begins a new statement.</summary>
        private bool LooksLikeStatementStart()
        {
            int i = Cur.Start - 1;
            while (i >= 0 && m.Text[i] is ' ' or '\t') i--;
            if (i >= 0 && m.Text[i] != '\n' && m.Text[i] != '\r') return false;
            if (_i + 1 >= _t.Count) return false;
            var n = _t[_i + 1];
            return n.Type == DtsTokenType.Punct && n.Length == 1 && m.Text[n.Start] is '=' or '{';
        }
    }
}

/// <summary>Splits DTS text into tokens (comments, strings, directives, labels, references, words, punctuation).</summary>
public static class DtsLexer
{
    private static readonly HashSet<string> Directives =
        ["include", "include_next", "define", "undef", "if", "ifdef", "ifndef", "elif", "else", "endif", "error", "warning", "pragma", "line"];

    /// <summary>Characters of node and property names (and numbers).</summary>
    public static bool IsNameChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is ',' or '.' or '_' or '+' or '*' or '#' or '?' or '@' or '-';

    public static bool IsLabelStart(char c) => char.IsAsciiLetter(c) || c == '_';

    public static bool IsLabelChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    public static List<DtsSourceToken> Tokenize(string s)
    {
        var list = new List<DtsSourceToken>();
        int i = 0, n = s.Length;
        bool lineStart = true;
        while (i < n)
        {
            char c = s[i];
            if (c == '\n')
            {
                lineStart = true;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            int start = i;
            if (c == '/' && i + 1 < n && s[i + 1] == '/')
            {
                while (i < n && s[i] != '\n') i++;
                list.Add(new DtsSourceToken(DtsTokenType.Comment, start, i - start));
                continue;
            }
            if (c == '/' && i + 1 < n && s[i + 1] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
                list.Add(new DtsSourceToken(DtsTokenType.Comment, start, i - start));
                continue;
            }
            bool wasLineStart = lineStart;
            lineStart = false;
            if (c == '#' && wasLineStart && IsDirective(s, i))
            {
                // to the end of the line, with "\" continuations; a trailing // comment stays in the token
                while (i < n)
                {
                    if (s[i] == '\n')
                    {
                        int b = i - 1;
                        if (b >= 0 && s[b] == '\r') b--;
                        if (b >= 0 && s[b] == '\\')
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                    if (s[i] == '/' && i + 1 < n && s[i + 1] == '*')
                    {
                        int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        i = end < 0 ? n : end + 2;
                        continue;
                    }
                    i++;
                }
                int len = i - start;
                while (len > 0 && s[start + len - 1] == '\r') len--;
                list.Add(new DtsSourceToken(DtsTokenType.Directive, start, len));
                continue;
            }
            if (c == '"' || c == '\'')
            {
                i++;
                while (i < n && s[i] != c && s[i] != '\n')
                {
                    if (s[i] == '\\' && i + 1 < n && s[i + 1] != '\n') i++;
                    i++;
                }
                if (i < n && s[i] == c) i++;
                list.Add(new DtsSourceToken(c == '"' ? DtsTokenType.String : DtsTokenType.CharLiteral, start, i - start));
                continue;
            }
            if (c == '/' && i + 1 < n && char.IsAsciiLetter(s[i + 1]))
            {
                int j = i + 1;
                while (j < n && (char.IsAsciiLetterOrDigit(s[j]) || s[j] == '-')) j++;
                if (j < n && s[j] == '/')
                {
                    list.Add(new DtsSourceToken(DtsTokenType.Keyword, start, j + 1 - start));
                    i = j + 1;
                    continue;
                }
            }
            if (c == '&')
            {
                int j = i + 1;
                if (j < n && s[j] == '{')
                {
                    while (j < n && s[j] != '}' && s[j] != '\n') j++;
                    if (j < n && s[j] == '}') j++;
                    list.Add(new DtsSourceToken(DtsTokenType.Reference, start, j - start));
                    i = j;
                    continue;
                }
                if (j < n && IsLabelStart(s[j]))
                {
                    while (j < n && IsLabelChar(s[j])) j++;
                    list.Add(new DtsSourceToken(DtsTokenType.Reference, start, j - start));
                    i = j;
                    continue;
                }
                if (j < n && s[j] == '&')
                {
                    list.Add(new DtsSourceToken(DtsTokenType.Punct, start, 2));
                    i += 2;
                    continue;
                }
                // a lone '&' (typing a reference): its own token
                list.Add(new DtsSourceToken(DtsTokenType.Reference, start, 1));
                i++;
                continue;
            }
            if (IsNameChar(c))
            {
                int j = i;
                while (j < n && IsNameChar(s[j])) j++;
                // "label:" (not "a::b"); the label must be a C identifier
                if (j < n && s[j] == ':' && (j + 1 >= n || s[j + 1] != ':') && IsLabelStart(c) && AllLabelChars(s, i, j))
                {
                    list.Add(new DtsSourceToken(DtsTokenType.Label, start, j + 1 - start));
                    i = j + 1;
                    continue;
                }
                list.Add(new DtsSourceToken(DtsTokenType.Word, start, j - start));
                i = j;
                continue;
            }
            // two-character operators are not brackets
            if (i + 1 < n && (c, s[i + 1]) is ('<', '<') or ('>', '>') or ('<', '=') or ('>', '=') or ('=', '=') or ('!', '=') or ('|', '|'))
            {
                list.Add(new DtsSourceToken(DtsTokenType.Punct, start, 2));
                i += 2;
                continue;
            }
            list.Add(new DtsSourceToken(DtsTokenType.Punct, start, 1));
            i++;
        }
        return list;
    }

    private static bool AllLabelChars(string s, int from, int to)
    {
        for (int k = from; k < to; k++)
            if (!IsLabelChar(s[k])) return false;
        return true;
    }

    private static bool IsDirective(string s, int i)
    {
        int w = i + 1;
        while (w < s.Length && s[w] is ' ' or '\t') w++;
        int ws = w;
        while (w < s.Length && char.IsAsciiLetter(s[w]) || w < s.Length && s[w] == '_') w++;
        return Directives.Contains(s[ws..w]) || ws == w && (w >= s.Length || s[w] is '\n' or '\r');
    }
}
