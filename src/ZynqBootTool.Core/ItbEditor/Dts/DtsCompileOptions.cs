namespace ItbEditor.Core.Dts;

/// <summary>Options for <see cref="DtsCompiler"/>.</summary>
public sealed class DtsCompileOptions
{
    /// <summary>Directories searched for #include, /include/ and /incbin/ files (like dtc -i / cpp -I).</summary>
    public List<string> IncludePaths { get; set; } = [];

    /// <summary>Predefined macros (like cpp -D). A null value defines the macro as 1.</summary>
    public Dictionary<string, string?> Defines { get; set; } = [];

    /// <summary>Run the built-in C preprocessor before parsing (default true).</summary>
    public bool Preprocess { get; set; } = true;

    /// <summary>Generate the __symbols__ node (dtc -@).</summary>
    public bool GenerateSymbols { get; set; }

    /// <summary>Base directory for relative paths when the source has no file name.</summary>
    public string? BaseDirectory { get; set; }

    /// <summary>Run dtc's semantic checks (reg format, unit addresses, buses, phandle arguments, ...); default true.</summary>
    public bool RunChecks { get; set; } = true;

    /// <summary>Which checks run (dtc -W / -E); null for dtc's defaults.</summary>
    public DtsCheckOptions? CheckOptions { get; set; }

    /// <summary>Extra padding bytes added to the output blob (dtc -p).</summary>
    public int Padding { get; set; }

    /// <summary>Optional virtual file system hook (path → text). Falls back to disk when null or returning null.</summary>
    public Func<string, string?>? TextFileProvider { get; set; }

    /// <summary>Optional virtual file system hook (path → bytes). Falls back to disk when null or returning null.</summary>
    public Func<string, byte[]?>? BinaryFileProvider { get; set; }

    /// <summary>
    /// Finds an #include / /include/ file the way the compiler does: the including file's folder first for
    /// "file", the include paths, then the base directory. Returns null if it does not exist.
    /// </summary>
    public string? ResolveFile(string name, string? currentFile, bool angle)
    {
        var candidates = new List<string>();
        if (Path.IsPathRooted(name))
        {
            candidates.Add(name);
        }
        else
        {
            if (!angle)
            {
                var dir = currentFile != null ? Path.GetDirectoryName(Path.GetFullPath(currentFile)) : BaseDirectory;
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, name));
            }
            foreach (var inc in IncludePaths)
                if (!string.IsNullOrWhiteSpace(inc)) candidates.Add(Path.Combine(inc, name));
            if (angle)
            {
                var dir = currentFile != null ? Path.GetDirectoryName(Path.GetFullPath(currentFile)) : BaseDirectory;
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, name));
            }
            if (!string.IsNullOrEmpty(BaseDirectory)) candidates.Add(Path.Combine(BaseDirectory, name));
        }

        foreach (var c in candidates)
        {
            if (TextFileProvider?.Invoke(c) != null || BinaryFileProvider?.Invoke(c) != null) return c;
            try
            {
                if (File.Exists(c)) return Path.GetFullPath(c);
            }
            catch
            {
                // ignore malformed paths
            }
        }
        return null;
    }

    internal string? ReadText(string path)
    {
        var t = TextFileProvider?.Invoke(path);
        if (t != null) return t;
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    internal byte[]? ReadBinary(string path)
    {
        var b = BinaryFileProvider?.Invoke(path);
        if (b != null) return b;
        try
        {
            return File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
    }
}
