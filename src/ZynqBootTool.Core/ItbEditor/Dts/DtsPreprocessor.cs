using System.Text;
using System.Text.RegularExpressions;

namespace ItbEditor.Core.Dts;

/// <summary>
/// A C-preprocessor subset sufficient for Linux/U-Boot device tree sources:
/// #include, #define (object and function-like, #, ##, variadic), #undef,
/// #if/#ifdef/#ifndef/#elif/#else/#endif, #error, #warning, line markers and
/// dtc's own /include/ directive. Unknown '#' lines (e.g. "#address-cells = ...")
/// are passed through unchanged, like "cpp -x assembler-with-cpp" does.
/// </summary>
public sealed partial class DtsPreprocessor
{
    private sealed class Macro
    {
        public required string Name;
        public List<string>? Params; // null => object-like
        public bool Variadic;
        public required string Body;
    }

    private sealed class CondState
    {
        public bool ParentActive;
        public bool Active;
        public bool AnyTaken;
        public bool SeenElse;
    }

    private readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    private readonly StringBuilder _out = new();
    private readonly SourceMap _map = new();
    private readonly List<DtsDiagnostic> _diagnostics;
    private readonly DtsCompileOptions _options;
    private int _depth;

    public DtsPreprocessor(DtsCompileOptions options, List<DtsDiagnostic> diagnostics)
    {
        _options = options;
        _diagnostics = diagnostics;
        _macros["__DTS__"] = new Macro { Name = "__DTS__", Body = "1" };
        foreach (var (k, v) in options.Defines)
            _macros[k] = new Macro { Name = k, Body = v ?? "1" };
    }

    public string Output => _out.ToString();
    public SourceMap Map => _map;

    public void Process(string text, string? filePath) => ProcessFile(text, filePath);

    /// <summary>
    /// Without the C preprocessor (dtc without cpp): only comments are removed and dtc's own /include/ "file"
    /// is expanded; '#' lines and macros stay as they are.
    /// </summary>
    public void ProcessIncludesOnly(string text, string? filePath)
    {
        _cpp = false;
        ProcessFile(text, filePath);
    }

    private bool _cpp = true;

    private void Diag(DtsSeverity sev, string msg, string? file, int line) =>
        _diagnostics.Add(new DtsDiagnostic(sev, msg, file, line, 1));

    private void Emit(string line, string? file, int lineNo)
    {
        _out.Append(line).Append('\n');
        _map.Add(file, lineNo);
    }

    private void ProcessFile(string text, string? file)
    {
        if (++_depth > 64)
        {
            Diag(DtsSeverity.Error, "#include nested too deeply", file, 1);
            _depth--;
            return;
        }

        var physical = StripComments(StripBom(text).Replace("\r\n", "\n").Replace('\r', '\n')).Split('\n');
        var conds = new Stack<CondState>();
        bool Active() => conds.Count == 0 || conds.Peek().Active;

        int i = 0;
        while (i < physical.Length)
        {
            int startLine = i + 1;
            var line = physical[i++];
            // line continuation
            while (_cpp && line.EndsWith('\\') && i < physical.Length)
                line = line[..^1] + physical[i++];

            var trimmed = line.TrimStart();
            if (_cpp && trimmed.StartsWith('#'))
            {
                var rest = trimmed[1..].TrimStart();
                var m = DirectiveRegex().Match(rest);
                string directive = m.Success ? m.Value : "";
                string args = rest[directive.Length..].Trim();

                // line marker: "# 12 "file"" (output of an external cpp)
                if (rest.Length > 0 && char.IsAsciiDigit(rest[0]))
                    continue;

                switch (directive)
                {
                    case "ifdef":
                    case "ifndef":
                    {
                        bool parent = Active();
                        bool defined = _macros.ContainsKey(FirstIdent(args));
                        bool cond = directive == "ifdef" ? defined : !defined;
                        conds.Push(new CondState { ParentActive = parent, Active = parent && cond, AnyTaken = cond });
                        continue;
                    }
                    case "if":
                    {
                        bool parent = Active();
                        bool cond = parent && EvalCondition(args, file, startLine);
                        conds.Push(new CondState { ParentActive = parent, Active = parent && cond, AnyTaken = cond });
                        continue;
                    }
                    case "elif":
                    {
                        if (conds.Count == 0) { Diag(DtsSeverity.Error, "#elif without #if", file, startLine); continue; }
                        var st = conds.Peek();
                        if (st.SeenElse) Diag(DtsSeverity.Error, "#elif after #else", file, startLine);
                        if (st.AnyTaken || !st.ParentActive) st.Active = false;
                        else
                        {
                            bool cond = EvalCondition(args, file, startLine);
                            st.Active = cond;
                            st.AnyTaken = cond;
                        }
                        continue;
                    }
                    case "else":
                    {
                        if (conds.Count == 0) { Diag(DtsSeverity.Error, "#else without #if", file, startLine); continue; }
                        var st = conds.Peek();
                        if (st.SeenElse) Diag(DtsSeverity.Error, "Duplicate #else", file, startLine);
                        st.SeenElse = true;
                        st.Active = st.ParentActive && !st.AnyTaken;
                        st.AnyTaken = true;
                        continue;
                    }
                    case "endif":
                        if (conds.Count == 0) Diag(DtsSeverity.Error, "#endif without #if", file, startLine);
                        else conds.Pop();
                        continue;
                }

                if (!Active()) continue;

                switch (directive)
                {
                    case "include":
                    case "include_next":
                        DoInclude(args.StartsWith('"') || args.StartsWith('<') ? args : ExpandMacros(args, []),
                            file, startLine, angleAllowed: true);
                        continue;
                    case "define":
                        DoDefine(args, file, startLine);
                        continue;
                    case "undef":
                        _macros.Remove(FirstIdent(args));
                        continue;
                    case "error":
                        Diag(DtsSeverity.Error, "#error " + args, file, startLine);
                        continue;
                    case "warning":
                        Diag(DtsSeverity.Warning, "#warning " + args, file, startLine);
                        continue;
                    case "pragma":
                    case "line":
                    case "ident":
                        continue;
                    case "":
                        if (rest.Length == 0) continue; // null directive
                        break;
                }
                // unknown directive => ordinary DTS text such as "#address-cells = <1>;"
            }

            if (!Active()) continue;

            // function-like macro invocation spanning several lines
            int joins = 0;
            while (_cpp && i < physical.Length && joins < 200 && HasOpenMacroCall(line))
            {
                line = line + " " + physical[i++].Trim();
                joins++;
            }

            // dtc's lexical /include/ "file" may appear anywhere in a line
            int inc = IndexOfOutsideStrings(line, "/include/");
            while (inc >= 0)
            {
                var before = line[..inc];
                var after = line[(inc + "/include/".Length)..].TrimStart();
                if (!after.StartsWith('"') || after.IndexOf('"', 1) < 0)
                {
                    Diag(DtsSeverity.Error, "Malformed /include/ directive (expected a quoted file name)", file, startLine);
                    break;
                }
                int close = after.IndexOf('"', 1);
                if (before.Trim().Length > 0) Emit(_cpp && _macros.Count > 0 ? ExpandMacros(before, []) : before, file, startLine);
                DoInclude(after[..(close + 1)], file, startLine, angleAllowed: false);
                line = after[(close + 1)..];
                inc = IndexOfOutsideStrings(line, "/include/");
            }
            if (line.Trim().Length == 0 && trimmed.Length > 0) continue;

            Emit(_cpp && _macros.Count > 0 ? ExpandMacros(line, []) : line, file, startLine);
        }

        if (conds.Count > 0) Diag(DtsSeverity.Error, "Unterminated #if/#ifdef block", file, physical.Length);
        _depth--;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex DirectiveRegex();

    private static int IndexOfOutsideStrings(string text, string what)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"')
            {
                i++;
                while (i < text.Length && text[i] != '"') { if (text[i] == '\\') i++; i++; }
                i++;
                continue;
            }
            if (string.CompareOrdinal(text, i, what, 0, what.Length) == 0) return i;
            i++;
        }
        return -1;
    }

    /// <summary>True if the line contains a function-like macro call whose argument list is not closed.</summary>
    private bool HasOpenMacroCall(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"' || c == '\'')
            {
                i++;
                while (i < text.Length && text[i] != c) { if (text[i] == '\\') i++; i++; }
                i++;
                continue;
            }
            if (char.IsAsciiDigit(c))
            {
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                if (_macros.TryGetValue(text[start..i], out var m) && m.Params != null)
                {
                    int j = i;
                    while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                    if (j < text.Length && text[j] == '(')
                    {
                        int depth = 0;
                        for (; j < text.Length; j++)
                        {
                            if (text[j] == '(') depth++;
                            else if (text[j] == ')' && --depth == 0) break;
                        }
                        if (depth > 0) return true;
                        i = j;
                    }
                }
                continue;
            }
            i++;
        }
        return false;
    }

    private static string FirstIdent(string s)
    {
        var m = DirectiveRegex().Match(s.Trim());
        return m.Success ? m.Value : "";
    }

    private void DoInclude(string spec, string? currentFile, int line, bool angleAllowed)
    {
        spec = spec.Trim();
        if (spec.EndsWith(';')) spec = spec[..^1].Trim();
        string name;
        bool angle = false;
        if (spec.Length >= 2 && spec[0] == '"' && spec.IndexOf('"', 1) > 0)
            name = spec[1..spec.IndexOf('"', 1)];
        else if (angleAllowed && spec.Length >= 2 && spec[0] == '<' && spec.IndexOf('>') > 0)
        {
            name = spec[1..spec.IndexOf('>')];
            angle = true;
        }
        else
        {
            Diag(DtsSeverity.Error, $"Malformed include directive: {spec}", currentFile, line);
            return;
        }

        var path = _options.ResolveFile(name, currentFile, angle);
        if (path == null)
        {
            Diag(DtsSeverity.Error, $"Include file not found: {name}", currentFile, line);
            return;
        }
        var content = _options.ReadText(path);
        if (content == null)
        {
            Diag(DtsSeverity.Error, $"Cannot read include file: {path}", currentFile, line);
            return;
        }
        ProcessFile(content, path);
    }

    private void DoDefine(string args, string? file, int line)
    {
        var m = DirectiveRegex().Match(args);
        if (!m.Success)
        {
            Diag(DtsSeverity.Error, "Macro name expected after #define", file, line);
            return;
        }
        string name = m.Value;
        string rest = args[name.Length..];
        if (rest.StartsWith('('))
        {
            int close = rest.IndexOf(')');
            if (close < 0)
            {
                Diag(DtsSeverity.Error, $"Missing ')' in parameter list of macro {name}", file, line);
                return;
            }
            var ps = rest[1..close].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            bool variadic = false;
            if (ps.Count > 0 && ps[^1].EndsWith("..."))
            {
                variadic = true;
                var last = ps[^1][..^3].Trim();
                ps[^1] = last.Length == 0 ? "__VA_ARGS__" : last;
            }
            _macros[name] = new Macro { Name = name, Params = ps, Variadic = variadic, Body = rest[(close + 1)..].Trim() };
        }
        else
        {
            _macros[name] = new Macro { Name = name, Body = rest.Trim() };
        }
    }

    private bool EvalCondition(string expr, string? file, int line)
    {
        // replace defined(X) / defined X before macro expansion
        expr = DefinedRegex().Replace(expr, mm =>
        {
            var id = mm.Groups[1].Success ? mm.Groups[1].Value : mm.Groups[2].Value;
            return _macros.ContainsKey(id) ? "1" : "0";
        });
        expr = ExpandMacros(expr, []);
        // any remaining identifiers evaluate to 0
        expr = IdentRegex().Replace(expr, "0");
        try
        {
            return ExpressionEvaluator.Evaluate(expr, signedCompare: true) != 0;
        }
        catch (Exception ex)
        {
            Diag(DtsSeverity.Error, $"Invalid #if expression '{expr}': {ex.Message}", file, line);
            return false;
        }
    }

    [GeneratedRegex(@"\bdefined\s*(?:\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)|([A-Za-z_][A-Za-z0-9_]*))")]
    private static partial Regex DefinedRegex();

    [GeneratedRegex(@"(?<![0-9A-Za-z_'])[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex IdentRegex();

    /// <summary>Removes a leading UTF-8 byte order mark (e.g. files saved by Windows Notepad).</summary>
    public static string StripBom(string s) => s.Length > 0 && s[0] == '﻿' ? s[1..] : s;

    /// <summary>Removes // and /* */ comments while keeping line structure and string literals intact.</summary>
    public static string StripComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                int start = i++;
                while (i < s.Length && s[i] != c && s[i] != '\n')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) i++;
                    i++;
                }
                if (i < s.Length && s[i] == c) i++;
                sb.Append(s, start, i - start);
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                i += 2;
                sb.Append(' ');
                while (i < s.Length && !(s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/'))
                {
                    if (s[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(s.Length, i + 2);
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private string ExpandMacros(string text, HashSet<string> disabled)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"' || c == '\'')
            {
                int start = i++;
                while (i < text.Length && text[i] != c)
                {
                    if (text[i] == '\\' && i + 1 < text.Length) i++;
                    i++;
                }
                if (i < text.Length) i++;
                sb.Append(text, start, i - start);
                continue;
            }
            if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '.')) i++;
                sb.Append(text, start, i - start);
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                string id = text[start..i];
                if (!_macros.TryGetValue(id, out var macro) || disabled.Contains(id))
                {
                    sb.Append(id);
                    continue;
                }
                if (macro.Params == null)
                {
                    var inner = new HashSet<string>(disabled) { id };
                    sb.Append(ExpandMacros(macro.Body, inner));
                    continue;
                }
                // function-like: need '('
                int j = i;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j >= text.Length || text[j] != '(')
                {
                    sb.Append(id);
                    continue;
                }
                var args = ParseArgs(text, ref j);
                if (args == null)
                {
                    sb.Append(id);
                    continue;
                }
                i = j;
                sb.Append(ExpandFunctionMacro(macro, args, disabled));
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static List<string>? ParseArgs(string text, ref int pos)
    {
        // text[pos] == '('
        var args = new List<string>();
        int depth = 0;
        var cur = new StringBuilder();
        int i = pos;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' || c == '\'')
            {
                int start = i++;
                while (i < text.Length && text[i] != c)
                {
                    if (text[i] == '\\') i++;
                    i++;
                }
                cur.Append(text, start, Math.Min(i + 1, text.Length) - start);
                continue;
            }
            if (c == '(')
            {
                if (depth++ == 0) continue;
            }
            else if (c == ')')
            {
                if (--depth == 0)
                {
                    args.Add(cur.ToString().Trim());
                    pos = i + 1;
                    return args;
                }
            }
            else if (c == ',' && depth == 1)
            {
                args.Add(cur.ToString().Trim());
                cur.Clear();
                continue;
            }
            cur.Append(c);
        }
        return null; // unbalanced
    }

    private string ExpandFunctionMacro(Macro macro, List<string> args, HashSet<string> disabled)
    {
        var ps = macro.Params!;
        if (args.Count == 1 && args[0].Length == 0 && ps.Count == 0) args.Clear();
        if (macro.Variadic && args.Count > ps.Count)
        {
            var va = string.Join(", ", args.Skip(ps.Count - 1));
            args = args.Take(ps.Count - 1).Append(va).ToList();
        }
        while (args.Count < ps.Count) args.Add("");

        var body = macro.Body;
        var result = new StringBuilder();
        int i = 0;
        while (i < body.Length)
        {
            char c = body[i];
            if (c == '"' || c == '\'')
            {
                int start = i++;
                while (i < body.Length && body[i] != c)
                {
                    if (body[i] == '\\') i++;
                    i++;
                }
                if (i < body.Length) i++;
                result.Append(body, start, i - start);
                continue;
            }
            // '#' stringizes, but neither half of a '##' paste operator does
            if (c == '#' && !(i + 1 < body.Length && body[i + 1] == '#') && !(i > 0 && body[i - 1] == '#'))
            {
                // stringize
                int j = i + 1;
                while (j < body.Length && char.IsWhiteSpace(body[j])) j++;
                int s = j;
                while (j < body.Length && (char.IsAsciiLetterOrDigit(body[j]) || body[j] == '_')) j++;
                int idx = ps.IndexOf(body[s..j]);
                if (idx >= 0)
                {
                    result.Append('"').Append(args[idx].Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                    i = j;
                    continue;
                }
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < body.Length && (char.IsAsciiLetterOrDigit(body[i]) || body[i] == '_')) i++;
                string id = body[start..i];
                int idx = ps.IndexOf(id);
                if (idx >= 0)
                {
                    bool pasted = IsAdjacentToPaste(body, start, i);
                    result.Append(pasted ? args[idx] : ExpandMacros(args[idx], disabled));
                }
                else
                {
                    result.Append(id);
                }
                continue;
            }
            result.Append(c);
            i++;
        }
        var pastedText = PasteRegex().Replace(result.ToString(), "");
        var inner = new HashSet<string>(disabled) { macro.Name };
        return ExpandMacros(pastedText, inner);
    }

    private static bool IsAdjacentToPaste(string body, int start, int end)
    {
        int a = start - 1;
        while (a >= 0 && char.IsWhiteSpace(body[a])) a--;
        if (a >= 1 && body[a] == '#' && body[a - 1] == '#') return true;
        int b = end;
        while (b < body.Length && char.IsWhiteSpace(body[b])) b++;
        return b + 1 < body.Length && body[b] == '#' && body[b + 1] == '#';
    }

    [GeneratedRegex(@"\s*##\s*")]
    private static partial Regex PasteRegex();
}
