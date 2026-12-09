using System.Globalization;
using System.Text;

namespace ZynqBootTool.Core.Compare;

/// <summary>One line of a diff: ' ' unchanged, '-' only on the left, '+' only on the right.</summary>
public readonly record struct DiffLine(char Op, string Text, int LeftLine, int RightLine);

/// <summary>Line diff (Myers' O(ND) algorithm) and unified output with context.</summary>
public static class TextDiff
{
    /// <summary>Above this many changed lines the middle part is shown as removed and added in full.</summary>
    public const int MaxEditDistance = 2000;

    public static IReadOnlyList<string> SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>Every line of both texts in order, marked as kept, removed or added.</summary>
    public static IReadOnlyList<DiffLine> Diff(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var result = new List<DiffLine>(Math.Max(left.Count, right.Count));
        int prefix = 0;
        while (prefix < left.Count && prefix < right.Count && left[prefix] == right[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < left.Count - prefix && suffix < right.Count - prefix &&
               left[left.Count - 1 - suffix] == right[right.Count - 1 - suffix])
        {
            suffix++;
        }

        for (int i = 0; i < prefix; i++)
        {
            result.Add(new DiffLine(' ', left[i], i + 1, i + 1));
        }

        int n = left.Count - prefix - suffix;
        int m = right.Count - prefix - suffix;
        var ops = Myers(left, prefix, n, right, prefix, m);
        int li = prefix, ri = prefix;
        foreach (char op in ops)
        {
            switch (op)
            {
                case ' ':
                    result.Add(new DiffLine(' ', left[li], li + 1, ri + 1));
                    li++;
                    ri++;
                    break;
                case '-':
                    result.Add(new DiffLine('-', left[li], li + 1, 0));
                    li++;
                    break;
                default:
                    result.Add(new DiffLine('+', right[ri], 0, ri + 1));
                    ri++;
                    break;
            }
        }

        for (int i = 0; i < suffix; i++)
        {
            result.Add(new DiffLine(' ', left[li + i], li + i + 1, ri + i + 1));
        }

        return result;
    }

    /// <summary>Edit script for left[a..a+n) → right[b..b+m): ' ', '-' or '+' per step.</summary>
    private static List<char> Myers(IReadOnlyList<string> left, int a, int n, IReadOnlyList<string> right, int b, int m)
    {
        var ops = new List<char>(n + m);
        if (n == 0 || m == 0)
        {
            ops.AddRange(Enumerable.Repeat('-', n));
            ops.AddRange(Enumerable.Repeat('+', m));
            return ops;
        }

        // Lines are compared often: map them to integers first.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Id(string s)
        {
            if (!ids.TryGetValue(s, out int id))
            {
                id = ids.Count;
                ids[s] = id;
            }

            return id;
        }

        var x1 = new int[n];
        var y1 = new int[m];
        for (int i = 0; i < n; i++)
        {
            x1[i] = Id(left[a + i]);
        }

        for (int i = 0; i < m; i++)
        {
            y1[i] = Id(right[b + i]);
        }

        int max = Math.Min(n + m, MaxEditDistance);
        var v = new int[2 * max + 2];
        int offset = max + 1;
        var trace = new List<int[]>();
        int found = -1;
        for (int d = 0; d <= max; d++)
        {
            // Saves V[-d..d] as left by the previous round, for the backtrack (memory O(D²)).
            var snapshot = new int[2 * d + 1];
            for (int k = -d; k <= d; k++)
            {
                snapshot[k + d] = v[k + offset];
            }

            trace.Add(snapshot);
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[k - 1 + offset] < v[k + 1 + offset]) ? v[k + 1 + offset] : v[k - 1 + offset] + 1;
                int y = x - k;
                while (x < n && y < m && x1[x] == y1[y])
                {
                    x++;
                    y++;
                }

                v[k + offset] = x;
                if (x >= n && y >= m)
                {
                    found = d;
                    break;
                }
            }

            if (found >= 0)
            {
                break;
            }
        }

        if (found < 0)
        {
            ops.AddRange(Enumerable.Repeat('-', n));
            ops.AddRange(Enumerable.Repeat('+', m));
            return ops;
        }

        // Backtrack from (n, m); trace[d] holds V as it was before round d.
        int cx = n, cy = m;
        var reversed = new List<char>(n + m);
        for (int d = found; d > 0; d--)
        {
            var prev = trace[d];
            int k = cx - cy;
            int Get(int kk) => prev[kk + d];
            int prevK = k == -d || (k != d && Get(k - 1) < Get(k + 1)) ? k + 1 : k - 1;
            int prevX = Get(prevK);
            int prevY = prevX - prevK;
            while (cx > prevX && cy > prevY)
            {
                reversed.Add(' ');
                cx--;
                cy--;
            }

            if (cx == prevX)
            {
                reversed.Add('+');
                cy--;
            }
            else
            {
                reversed.Add('-');
                cx--;
            }
        }

        while (cx > 0 && cy > 0)
        {
            reversed.Add(' ');
            cx--;
            cy--;
        }

        reversed.Reverse();
        ops.AddRange(reversed);
        return ops;
    }

    /// <summary>Unified diff ("@@ -a,b +c,d @@" hunks); empty when the texts are equal.</summary>
    public static string Unified(string left, string right, int context = 3, string leftName = "left", string rightName = "right")
    {
        var lines = Diff(SplitLines(left), SplitLines(right));
        if (lines.All(l => l.Op == ' '))
        {
            return "";
        }

        var sb = new StringBuilder();
        sb.Append("--- ").Append(leftName).Append('\n');
        sb.Append("+++ ").Append(rightName).Append('\n');
        int i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Op == ' ')
            {
                i++;
                continue;
            }

            int start = Math.Max(0, i - context);
            int end = i;

            // Extend the hunk while the next change is within 2 * context lines.
            while (true)
            {
                while (end < lines.Count && lines[end].Op != ' ')
                {
                    end++;
                }

                int next = end;
                while (next < lines.Count && lines[next].Op == ' ' && next - end < 2 * context + 1)
                {
                    next++;
                }

                if (next < lines.Count && lines[next].Op != ' ')
                {
                    end = next;
                    continue;
                }

                end = Math.Min(lines.Count, end + context);
                break;
            }

            var hunk = lines.Skip(start).Take(end - start).ToList();
            int leftStart = FirstLine(lines, start, l => l.LeftLine);
            int rightStart = FirstLine(lines, start, l => l.RightLine);
            int leftCount = hunk.Count(l => l.Op != '+');
            int rightCount = hunk.Count(l => l.Op != '-');
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"@@ -{(leftCount == 0 ? leftStart - 1 : leftStart)},{leftCount} +{(rightCount == 0 ? rightStart - 1 : rightStart)},{rightCount} @@\n"));
            foreach (var l in hunk)
            {
                sb.Append(l.Op).Append(l.Text).Append('\n');
            }

            i = end;
        }

        return sb.ToString();
    }

    /// <summary>Line number of a side at a diff position (for a hunk that starts with lines of the other side).</summary>
    private static int FirstLine(IReadOnlyList<DiffLine> lines, int from, Func<DiffLine, int> side)
    {
        for (int i = from; i < lines.Count; i++)
        {
            if (side(lines[i]) > 0)
            {
                return side(lines[i]);
            }
        }

        for (int i = from - 1; i >= 0; i--)
        {
            if (side(lines[i]) > 0)
            {
                return side(lines[i]) + 1;
            }
        }

        return 1;
    }
}
