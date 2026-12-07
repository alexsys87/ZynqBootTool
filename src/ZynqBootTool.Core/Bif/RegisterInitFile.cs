using System.Globalization;
using System.Text;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Bif;

/// <summary>
/// Register initialization file (BIF <c>[init]</c>): lines like <c>.set. 0xF8000008 = 0x0000DF0D;</c>.
/// Values may be expressions with + - * | &amp; ^ ~ &lt;&lt; &gt;&gt; and parentheses.
/// </summary>
public static class RegisterInitFile
{
    public static IReadOnlyList<RegisterInit> Parse(string text)
    {
        var list = new List<RegisterInit>();
        string clean = StripComments(text);
        foreach (var raw in clean.Split(';'))
        {
            string stmt = raw.Trim();
            if (stmt.Length == 0)
            {
                continue;
            }

            if (!stmt.StartsWith(".set.", StringComparison.OrdinalIgnoreCase))
            {
                throw new BootImageException($"Register init: expected '.set.', got '{Short(stmt)}'");
            }

            string body = stmt[5..];
            int eq = body.IndexOf('=');
            if (eq < 0)
            {
                throw new BootImageException($"Register init: missing '=' in '{Short(stmt)}'");
            }

            uint address = (uint)Expression.Evaluate(body[..eq]);
            uint value = (uint)Expression.Evaluate(body[(eq + 1)..]);
            list.Add(new RegisterInit(address, value));
        }

        if (list.Count > BootLayout.RegisterInitCount)
        {
            throw new BootImageException($"Register init: {list.Count} entries, at most {BootLayout.RegisterInitCount} fit the boot header");
        }

        return list;
    }

    public static string Format(IEnumerable<RegisterInit> values)
    {
        var sb = new StringBuilder();
        foreach (var r in values)
        {
            sb.Append(CultureInfo.InvariantCulture, $".set. 0x{r.Address:X8} = 0x{r.Value:X8};\n");
        }

        return sb.ToString();
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

    private static string StripComments(string text)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/' || text[i] == '#')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                sb.Append('\n');
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 1;
                sb.Append(' ');
            }
            else
            {
                sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    /// <summary>Tiny integer expression evaluator.</summary>
    private sealed class Expression
    {
        private readonly string _s;
        private int _p;

        private Expression(string s) => _s = s;

        public static ulong Evaluate(string text)
        {
            var e = new Expression(text);
            ulong v = e.Or();
            e.Skip();
            if (e._p != e._s.Length)
            {
                throw new BootImageException($"Register init: can't parse '{text.Trim()}'");
            }

            return v;
        }

        private void Skip()
        {
            while (_p < _s.Length && char.IsWhiteSpace(_s[_p]))
            {
                _p++;
            }
        }

        private bool Eat(string op)
        {
            Skip();
            if (string.CompareOrdinal(_s, _p, op, 0, op.Length) == 0)
            {
                _p += op.Length;
                return true;
            }

            return false;
        }

        private ulong Or()
        {
            ulong v = Xor();
            while (Eat("|"))
            {
                v |= Xor();
            }

            return v;
        }

        private ulong Xor()
        {
            ulong v = And();
            while (Eat("^"))
            {
                v ^= And();
            }

            return v;
        }

        private ulong And()
        {
            ulong v = Shift();
            while (Eat("&"))
            {
                v &= Shift();
            }

            return v;
        }

        private ulong Shift()
        {
            ulong v = Sum();
            while (true)
            {
                if (Eat("<<"))
                {
                    v <<= (int)Sum();
                }
                else if (Eat(">>"))
                {
                    v >>= (int)Sum();
                }
                else
                {
                    return v;
                }
            }
        }

        private ulong Sum()
        {
            ulong v = Product();
            while (true)
            {
                if (Eat("+"))
                {
                    v += Product();
                }
                else if (Eat("-"))
                {
                    v -= Product();
                }
                else
                {
                    return v;
                }
            }
        }

        private ulong Product()
        {
            ulong v = Unary();
            while (Eat("*"))
            {
                v *= Unary();
            }

            return v;
        }

        private ulong Unary()
        {
            if (Eat("~"))
            {
                return ~Unary() & 0xFFFFFFFF;
            }

            if (Eat("("))
            {
                ulong v = Or();
                if (!Eat(")"))
                {
                    throw new BootImageException("Register init: missing ')'");
                }

                return v;
            }

            Skip();
            int start = _p;
            while (_p < _s.Length && (char.IsLetterOrDigit(_s[_p])))
            {
                _p++;
            }

            if (start == _p)
            {
                throw new BootImageException($"Register init: number expected in '{_s.Trim()}'");
            }

            return BifDocument.ParseNumber(_s[start.._p]);
        }
    }
}
