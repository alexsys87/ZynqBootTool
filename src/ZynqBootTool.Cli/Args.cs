using System.Globalization;

namespace ZynqBootTool.Cli;

/// <summary>Wrong command line: printed with the usage, exit code 2.</summary>
public sealed class UsageException : Exception
{
    public UsageException(string message) : base(message) { }
}

/// <summary>A failure reported as "error: ..." with exit code 1.</summary>
public sealed class CliException : Exception
{
    public CliException(string message) : base(message) { }
}

/// <summary>One option: "-o FILE", "--out FILE", "--out=FILE", or a flag.</summary>
public sealed record OptionSpec(string[] Names, string? ValueName, string Help)
{
    public bool HasValue => ValueName is not null;

    public string Key => Names[^1].TrimStart('-');

    public string Synopsis => string.Join(", ", Names) + (HasValue ? " " + ValueName : "");
}

/// <summary>Parsed command line of one command.</summary>
public sealed class ParsedArgs
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public List<string> Positional { get; } = new();

    public bool Has(string key) => _values.ContainsKey(key);

    public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;

    public string Require(string key, string what) =>
        Get(key) ?? throw new UsageException($"{what} is required (--{key})");

    public ulong? GetNumber(string key)
    {
        var s = Get(key);
        if (s is null)
        {
            return null;
        }

        return TryParseNumber(s, out ulong v) ? v : throw new UsageException($"--{key}: '{s}' is not a number");
    }

    public static bool TryParseNumber(string s, out ulong value)
    {
        s = s.Trim();
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            : ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static ParsedArgs Parse(IReadOnlyList<string> args, IReadOnlyList<OptionSpec> specs)
    {
        var result = new ParsedArgs();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a == "--")
            {
                result.Positional.AddRange(args.Skip(i + 1));
                break;
            }

            if (a.Length < 2 || a[0] != '-')
            {
                result.Positional.Add(a);
                continue;
            }

            string name = a;
            string? inline = null;
            int eq = a.IndexOf('=', StringComparison.Ordinal);
            if (a.StartsWith("--", StringComparison.Ordinal) && eq > 0)
            {
                name = a[..eq];
                inline = a[(eq + 1)..];
            }

            var spec = specs.FirstOrDefault(s => s.Names.Contains(name, StringComparer.Ordinal))
                ?? throw new UsageException($"unknown option '{name}'");
            if (!spec.HasValue)
            {
                if (inline is not null)
                {
                    throw new UsageException($"option '{name}' takes no value");
                }

                result._values[spec.Key] = "";
                continue;
            }

            if (inline is null)
            {
                if (i + 1 >= args.Count)
                {
                    throw new UsageException($"option '{name}' needs a value ({spec.ValueName})");
                }

                inline = args[++i];
            }

            result._values[spec.Key] = inline;
        }

        return result;
    }
}
