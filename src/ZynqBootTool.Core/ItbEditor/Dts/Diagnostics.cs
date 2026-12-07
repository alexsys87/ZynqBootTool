namespace ItbEditor.Core.Dts;

public enum DtsSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>A compiler message with source location.</summary>
public sealed record DtsDiagnostic(DtsSeverity Severity, string Message, string? File, int Line, int Column)
{
    /// <summary>Name of the dtc check that reported it (unit_address_vs_reg, ...), or null.</summary>
    public string? Code { get; init; }

    public override string ToString()
    {
        var loc = File is null ? $"{Line}:{Column}" : $"{System.IO.Path.GetFileName(File)}:{Line}:{Column}";
        return $"{loc}: {Severity.ToString().ToLowerInvariant()}: {Message}{(Code != null ? $" [{Code}]" : "")}";
    }
}

/// <summary>Thrown to abort compilation on a fatal syntax error.</summary>
public sealed class DtsSyntaxException(string message, int position) : Exception(message)
{
    public int Position { get; } = position;
}

/// <summary>Maps lines of preprocessed text back to their original file and line.</summary>
public sealed class SourceMap
{
    private readonly List<(string? File, int Line)> _lines = [];
    private int[]? _lineStarts;
    private string? _text;

    public void Add(string? file, int line) => _lines.Add((file, line));

    public int Count => _lines.Count;

    internal void Attach(string text)
    {
        _text = text;
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        _lineStarts = starts.ToArray();
    }

    /// <summary>Translates an offset in the preprocessed text to (file, line, column), all 1-based.</summary>
    public (string? File, int Line, int Column) Locate(int position)
    {
        if (_lineStarts == null || _text == null) return (null, 1, position + 1);
        position = Math.Clamp(position, 0, _text.Length);
        int idx = Array.BinarySearch(_lineStarts, position);
        if (idx < 0) idx = ~idx - 1;
        int col = position - _lineStarts[idx] + 1;
        if (idx < _lines.Count) return (_lines[idx].File, _lines[idx].Line, col);
        var last = _lines.Count > 0 ? _lines[^1] : (null, 1);
        return (last.File, last.Line, col);
    }

    /// <summary>File that produced the given position (used to resolve relative paths).</summary>
    public string? FileAt(int position) => Locate(position).File;
}
