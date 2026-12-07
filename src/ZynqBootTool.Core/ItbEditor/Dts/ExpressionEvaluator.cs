using System.Globalization;

namespace ItbEditor.Core.Dts;

/// <summary>
/// Evaluates C-style integer expressions as used by dtc cell expressions and by
/// preprocessor #if lines. Arithmetic is 64-bit two's complement.
/// </summary>
public sealed class ExpressionEvaluator
{
    private readonly List<string> _tokens;
    private int _pos;
    private readonly bool _signed;

    private ExpressionEvaluator(List<string> tokens, bool signedCompare)
    {
        _tokens = tokens;
        _signed = signedCompare;
    }

    /// <summary>Evaluates an expression. <paramref name="signedCompare"/> selects cpp (signed) or dtc (unsigned) semantics.</summary>
    public static ulong Evaluate(string expression, bool signedCompare = false)
    {
        var tokens = Tokenize(expression);
        if (tokens.Count == 0) throw new FormatException("Empty expression");
        var ev = new ExpressionEvaluator(tokens, signedCompare);
        ulong v = ev.Ternary();
        if (ev._pos != tokens.Count) throw new FormatException($"Unexpected '{tokens[ev._pos]}' in expression");
        return v;
    }

    private static readonly string[] MultiCharOps = ["<<", ">>", "<=", ">=", "==", "!=", "&&", "||"];

    private static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_')) i++;
                list.Add(s[start..i]);
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_')) i++;
                list.Add(s[start..i]);
                continue;
            }
            if (c == '\'')
            {
                int start = i++;
                while (i < s.Length && s[i] != '\'')
                {
                    if (s[i] == '\\') i++;
                    i++;
                }
                if (i >= s.Length) throw new FormatException("Unterminated character literal");
                i++;
                list.Add(s[start..i]);
                continue;
            }
            if (i + 1 < s.Length && MultiCharOps.Contains(s.Substring(i, 2)))
            {
                list.Add(s.Substring(i, 2));
                i += 2;
                continue;
            }
            if ("+-*/%&|^~!<>?:()".Contains(c))
            {
                list.Add(c.ToString());
                i++;
                continue;
            }
            throw new FormatException($"Unexpected character '{c}' in expression");
        }
        return list;
    }

    private string? Peek => _pos < _tokens.Count ? _tokens[_pos] : null;

    private bool Accept(string op)
    {
        if (Peek == op)
        {
            _pos++;
            return true;
        }
        return false;
    }

    private ulong Ternary()
    {
        ulong cond = LogicalOr();
        if (Accept("?"))
        {
            ulong a = Ternary();
            if (!Accept(":")) throw new FormatException("Expected ':' in conditional expression");
            ulong b = Ternary();
            return cond != 0 ? a : b;
        }
        return cond;
    }

    private ulong LogicalOr()
    {
        ulong v = LogicalAnd();
        while (Accept("||"))
        {
            ulong r = LogicalAnd();
            v = (v != 0 || r != 0) ? 1UL : 0UL;
        }
        return v;
    }

    private ulong LogicalAnd()
    {
        ulong v = BitOr();
        while (Accept("&&"))
        {
            ulong r = BitOr();
            v = (v != 0 && r != 0) ? 1UL : 0UL;
        }
        return v;
    }

    private ulong BitOr()
    {
        ulong v = BitXor();
        while (Peek == "|") { _pos++; v |= BitXor(); }
        return v;
    }

    private ulong BitXor()
    {
        ulong v = BitAnd();
        while (Accept("^")) v ^= BitAnd();
        return v;
    }

    private ulong BitAnd()
    {
        ulong v = Equality();
        while (Peek == "&") { _pos++; v &= Equality(); }
        return v;
    }

    private ulong Equality()
    {
        ulong v = Relational();
        while (true)
        {
            if (Accept("==")) v = v == Relational() ? 1UL : 0UL;
            else if (Accept("!=")) v = v != Relational() ? 1UL : 0UL;
            else return v;
        }
    }

    private bool Less(ulong a, ulong b) => _signed ? (long)a < (long)b : a < b;

    private ulong Relational()
    {
        ulong v = Shift();
        while (true)
        {
            if (Accept("<")) { var r = Shift(); v = Less(v, r) ? 1UL : 0UL; }
            else if (Accept(">")) { var r = Shift(); v = Less(r, v) ? 1UL : 0UL; }
            else if (Accept("<=")) { var r = Shift(); v = !Less(r, v) ? 1UL : 0UL; }
            else if (Accept(">=")) { var r = Shift(); v = !Less(v, r) ? 1UL : 0UL; }
            else return v;
        }
    }

    private ulong Shift()
    {
        ulong v = Additive();
        while (true)
        {
            if (Accept("<<")) { int n = (int)Additive(); v = n >= 64 ? 0 : v << n; }
            else if (Accept(">>"))
            {
                int n = (int)Additive();
                v = _signed ? (ulong)(n >= 64 ? ((long)v < 0 ? -1 : 0) : (long)v >> n) : (n >= 64 ? 0 : v >> n);
            }
            else return v;
        }
    }

    private ulong Additive()
    {
        ulong v = Multiplicative();
        while (true)
        {
            if (Accept("+")) v = unchecked(v + Multiplicative());
            else if (Accept("-")) v = unchecked(v - Multiplicative());
            else return v;
        }
    }

    private ulong Multiplicative()
    {
        ulong v = Unary();
        while (true)
        {
            if (Accept("*")) v = unchecked(v * Unary());
            else if (Accept("/"))
            {
                ulong r = Unary();
                if (r == 0) throw new DivideByZeroException("Division by zero in expression");
                v = _signed ? (ulong)((long)v / (long)r) : v / r;
            }
            else if (Accept("%"))
            {
                ulong r = Unary();
                if (r == 0) throw new DivideByZeroException("Division by zero in expression");
                v = _signed ? (ulong)((long)v % (long)r) : v % r;
            }
            else return v;
        }
    }

    private ulong Unary()
    {
        if (Accept("-")) return unchecked(0UL - Unary());
        if (Accept("+")) return Unary();
        if (Accept("~")) return ~Unary();
        if (Accept("!")) return Unary() == 0 ? 1UL : 0UL;
        return Primary();
    }

    private ulong Primary()
    {
        var t = Peek ?? throw new FormatException("Unexpected end of expression");
        _pos++;
        if (t == "(")
        {
            ulong v = Ternary();
            if (!Accept(")")) throw new FormatException("Expected ')'");
            return v;
        }
        if (t[0] == '\'') return ParseCharLiteral(t);
        if (char.IsAsciiDigit(t[0])) return ParseNumber(t);
        if (char.IsAsciiLetter(t[0]) || t[0] == '_')
            throw new FormatException($"Undefined identifier '{t}'");
        throw new FormatException($"Unexpected '{t}' in expression");
    }

    /// <summary>Parses a C integer literal: decimal, 0x hex, leading-0 octal, 0b binary, with U/L suffixes.</summary>
    public static ulong ParseNumber(string t)
    {
        var s = t.TrimEnd('u', 'U', 'l', 'L');
        try
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return ulong.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
                return Convert.ToUInt64(s[2..], 2);
            if (s.Length > 1 && s[0] == '0')
                return Convert.ToUInt64(s, 8);
            return ulong.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new FormatException($"Invalid integer literal '{t}'");
        }
    }

    /// <summary>Parses a character literal such as 'a' or '\n' (quotes included).</summary>
    public static ulong ParseCharLiteral(string t)
    {
        var body = t[1..^1];
        if (body.Length == 0) throw new FormatException("Empty character literal");
        int i = 0;
        int v = DecodeEscape(body, ref i);
        if (i != body.Length) throw new FormatException($"Character literal {t} has more than one character");
        return (ulong)v;
    }

    /// <summary>Decodes one (possibly escaped) character at <paramref name="i"/> and advances.</summary>
    public static int DecodeEscape(string s, ref int i)
    {
        char c = s[i++];
        if (c != '\\') return c;
        if (i >= s.Length) return '\\';
        c = s[i++];
        switch (c)
        {
            case 'a': return 7;
            case 'b': return 8;
            case 't': return 9;
            case 'n': return 10;
            case 'v': return 11;
            case 'f': return 12;
            case 'r': return 13;
            case 'x':
            {
                int v = 0, n = 0;
                while (n < 2 && i < s.Length && Uri.IsHexDigit(s[i]))
                {
                    v = v * 16 + Convert.ToInt32(s[i].ToString(), 16);
                    i++; n++;
                }
                return v;
            }
            default:
                if (c >= '0' && c <= '7')
                {
                    int v = c - '0', n = 1;
                    while (n < 3 && i < s.Length && s[i] >= '0' && s[i] <= '7')
                    {
                        v = v * 8 + (s[i] - '0');
                        i++; n++;
                    }
                    return v & 0xff;
                }
                return c;
        }
    }
}
