using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Indentation;
using ICSharpCode.AvalonEdit.Rendering;
using ItbEditor.Core.Dts;
using ItbEditor.Services;

namespace ItbEditor.Controls;

/// <summary>A diagnostic to show in the editor (1-based line and column).</summary>
public sealed record EditorDiagnostic(int Line, int Column, DtsSeverity Severity, string Message);

/// <summary>Where "go to definition" leads when it is another file.</summary>
public sealed class NavigationEventArgs(DtsLocation location, bool isBack = false) : EventArgs
{
    public DtsLocation Location { get; } = location;

    /// <summary>Alt+Left: returning, so the place is not remembered again.</summary>
    public bool IsBack { get; } = isBack;
}

/// <summary>
/// The DTS / ITS source editor: AvalonEdit with DTS highlighting, folding of nodes and comments, code
/// completion (labels, properties, values, macros, include files), hover help, go to definition (F12,
/// Ctrl+click) and back (Alt+Left), highlighting of the label under the caret and of matching brackets,
/// diagnostics with squiggles and a margin, and line commands (comment, duplicate, move).
/// </summary>
public sealed class CodeEditor : Border
{
    private readonly TextEditor _editor;
    private readonly DtsColorizer _colorizer;
    private readonly FoldingManager _folding;
    private readonly BracketRenderer _brackets;
    private readonly OccurrenceRenderer _occurrences;
    private readonly DiagnosticRenderer _diagnosticRenderer;
    private readonly DiagnosticMargin _diagnosticMargin;
    private readonly TextSegmentCollection<DiagnosticMarker> _markers;
    private readonly ToolTip _toolTip = new() { Placement = PlacementMode.Relative, StaysOpen = true };
    private readonly DispatcherTimer _parseTimer;
    private readonly Stack<(string? File, int Offset)> _back = new();
    private CompletionWindow? _completion;
    private bool _highlighting = true;

    private DtsSourceModel? _model;
    private int _modelVersion = -1;
    private int _appliedVersion = -1;
    private DtsSymbolIndex? _index;
    private int _indexVersion = -1;
    private int _version;

    public CodeEditor()
    {
        _editor = new TextEditor
        {
            ShowLineNumbers = true,
            WordWrap = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(2, 0, 0, 0),
            FontSize = 13,
            Background = Brushes.Transparent,
        };
        _editor.SetResourceReference(Control.FontFamilyProperty, "CodeFont");
        var o = _editor.Options;
        o.ConvertTabsToSpaces = false;
        o.IndentationSize = 8;
        o.HighlightCurrentLine = true;
        o.EnableHyperlinks = false;
        o.EnableEmailHyperlinks = false;
        o.CutCopyWholeLine = true;
        o.AllowScrollBelowDocument = true;
        o.EnableRectangularSelection = true;
        o.InheritWordWrapIndentation = true;
        _editor.TextArea.IndentationStrategy = new DtsIndentationStrategy();

        var view = _editor.TextArea.TextView;
        _colorizer = new DtsColorizer(this);
        view.LineTransformers.Add(_colorizer);
        _brackets = new BracketRenderer();
        _occurrences = new OccurrenceRenderer();
        _markers = new TextSegmentCollection<DiagnosticMarker>(_editor.Document);
        _diagnosticRenderer = new DiagnosticRenderer(_markers);
        view.BackgroundRenderers.Add(_occurrences);
        view.BackgroundRenderers.Add(_brackets);
        view.BackgroundRenderers.Add(_diagnosticRenderer);
        _diagnosticMargin = new DiagnosticMargin(_markers);
        _editor.TextArea.LeftMargins.Insert(0, _diagnosticMargin);
        _folding = FoldingManager.Install(_editor.TextArea);

        Child = _editor;
        SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
        SetResourceReference(BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(0, 2, 0, 2);

        _parseTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _parseTimer.Tick += (_, _) =>
        {
            _parseTimer.Stop();
            _ = RefreshModelAsync();
        };

        _editor.Document.Changed += (_, e) =>
        {
            _version++;
            // a comment opened or closed: the lines below change color too
            if (_colorizer.Invalidate(_editor.Document, e) && _highlighting)
                _editor.TextArea.TextView.Redraw(DispatcherPriority.Render);
            _parseTimer.Stop();
            _parseTimer.Start();
            TextChanged?.Invoke(this, EventArgs.Empty);
        };
        _editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            UpdateCaretDecorations();
            CaretMoved?.Invoke(this, EventArgs.Empty);
        };
        _editor.TextArea.TextEntering += OnTextEntering;
        _editor.TextArea.TextEntered += OnTextEntered;
        _editor.TextArea.PreviewKeyDown += OnPreviewKeyDown;
        _editor.TextArea.PreviewMouseLeftButtonDown += OnPreviewMouseDown;
        _editor.PreviewMouseWheel += OnPreviewMouseWheel;
        view.MouseHover += OnMouseHover;
        view.MouseHoverStopped += (_, _) => _toolTip.IsOpen = false;
        view.VisualLinesChanged += (_, _) => _diagnosticMargin.InvalidateVisual();
        ThemeService.ThemeChanged += (_, _) => UpdatePalette();
        Loaded += (_, _) => UpdatePalette();
        UpdatePalette();
    }

    // ------------------------------------------------------------------ public API

    /// <summary>The AvalonEdit control.</summary>
    public TextEditor TextEditor => _editor;

    public event EventHandler? TextChanged;
    public event EventHandler? CaretMoved;

    /// <summary>The model was parsed again (after a pause in typing): the outline refreshes.</summary>
    public event EventHandler? ModelUpdated;

    /// <summary>Go to definition leads into another file.</summary>
    public event EventHandler<NavigationEventArgs>? NavigateToFile;

    /// <summary>The user zoomed with Ctrl+wheel (+1 / -1).</summary>
    public event EventHandler<int>? ZoomRequested;

    /// <summary>The file being edited (for includes and relative paths); null for an untitled document.</summary>
    public Func<string?> DocumentPath { get; set; } = () => null;

    /// <summary>Include paths and macros used to find included files.</summary>
    public Func<DtsCompileOptions> CompileOptions { get; set; } = () => new DtsCompileOptions();

    /// <summary>Open completion lists while typing (else only with Ctrl+Space).</summary>
    public bool AutoCompletion { get; set; } = true;

    public string Text
    {
        get => _editor.Text;
        set
        {
            _completion?.Close();
            _editor.Document.Text = value;
            _editor.Document.UndoStack.ClearAll();
            _editor.CaretOffset = 0;
            _editor.ScrollToHome();
            _markers.Clear();
            _parseTimer.Stop(); // parsed right away, not again after the pause
            _modelVersion = _indexVersion = _appliedVersion = -1; // a new document (maybe another path, same text)
            _ = RefreshModelAsync();
        }
    }

    public int LineCount => _editor.Document.LineCount;

    public int CaretOffset
    {
        get => _editor.CaretOffset;
        set => _editor.CaretOffset = Math.Clamp(value, 0, _editor.Document.TextLength);
    }

    public string SelectedText => _editor.SelectedText;

    public bool HighlightingEnabled
    {
        get => _highlighting;
        set
        {
            _highlighting = value;
            _editor.TextArea.TextView.Redraw();
        }
    }

    public double EditorFontSize
    {
        get => _editor.FontSize;
        set => _editor.FontSize = Math.Clamp(value, 8, 32);
    }

    public int TabWidth
    {
        get => _editor.Options.IndentationSize;
        set => _editor.Options.IndentationSize = Math.Clamp(value, 1, 16);
    }

    public (int Line, int Column) CaretPosition => (_editor.TextArea.Caret.Line, _editor.TextArea.Caret.Column);

    public void FocusEditor()
    {
        _editor.Focus();
        _editor.TextArea.Focus();
    }

    /// <summary>The parsed document (parsed now if the text changed since).</summary>
    public DtsSourceModel Model
    {
        get
        {
            if (_model == null || _modelVersion != _version)
            {
                _model = DtsSourceModel.Parse(_editor.Text);
                _modelVersion = _version;
            }
            return _model;
        }
    }

    /// <summary>The parsed document if it is up to date with the text (no parse while typing), else null.</summary>
    public DtsSourceModel? CurrentModel => _model != null && _modelVersion == _version ? _model : null;

    /// <summary>The symbols of the document and its includes.</summary>
    public DtsSymbolIndex Index
    {
        get
        {
            var model = Model;
            if (_index == null || _indexVersion != _modelVersion || !ReferenceEquals(_index.Document, model))
            {
                _index = DtsSymbolIndex.Build(model, DocumentPath(), CompileOptions());
                _indexVersion = _modelVersion;
            }
            return _index;
        }
    }

    /// <summary>Parses in the background after a change and refreshes folding and the outline.</summary>
    public async Task RefreshModelAsync()
    {
        int version = _version;
        if (_appliedVersion == version) return; // folding and outline already show this text
        DtsSourceModel model;
        DtsSymbolIndex index;
        if (_model != null && _modelVersion == version && _index != null && _indexVersion == version && ReferenceEquals(_index.Document, _model))
        {
            // parsed already (completion or navigation asked for it): no second parse
            (model, index) = (_model, _index);
        }
        else
        {
            var text = _editor.Text;
            var path = DocumentPath();
            var options = CompileOptions();
            try
            {
                (model, index) = await Task.Run(() =>
                {
                    var m = DtsSourceModel.Parse(text);
                    return (m, DtsSymbolIndex.Build(m, path, options));
                });
            }
            catch (Exception)
            {
                return; // never let the editor fail on a parser problem
            }
            if (version != _version) return; // typed on meanwhile; the next pause parses again
        }
        _appliedVersion = version;
        _model = model;
        _modelVersion = version;
        _index = index;
        _indexVersion = version;
        UpdateFoldings(model);
        UpdateCaretDecorations();
        ModelUpdated?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ navigation

    public void GoToLine(int line, int column = 1)
    {
        var doc = _editor.Document;
        if (doc.LineCount == 0) return;
        var l = doc.GetLineByNumber(Math.Clamp(line, 1, doc.LineCount));
        GoToOffset(l.Offset + Math.Clamp(column - 1, 0, l.Length));
    }

    /// <summary>Moves the caret (unfolding what hides it) and scrolls it into view.</summary>
    public void GoToOffset(int offset, int selectLength = 0)
    {
        offset = Math.Clamp(offset, 0, _editor.Document.TextLength);
        foreach (var f in _folding.GetFoldingsContaining(offset)) f.IsFolded = false;
        _editor.Select(offset, Math.Clamp(selectLength, 0, _editor.Document.TextLength - offset));
        _editor.CaretOffset = offset + selectLength;
        var loc = _editor.Document.GetLocation(offset);
        _editor.ScrollTo(loc.Line, loc.Column);
        FocusEditor();
    }

    /// <summary>Forgets the places Alt+Left returns to.</summary>
    public void ClearHistory() => _back.Clear();

    /// <summary>Remembers the place before a jump, for Alt+Left.</summary>
    public void PushBack(string? file, int offset) => _back.Push((file, offset));

    /// <summary>The place to return to (Alt+Left), or null.</summary>
    public (string? File, int Offset)? PopBack() => _back.Count > 0 ? _back.Pop() : null;

    /// <summary>Alt+Left: back to where the last "go to definition" started.</summary>
    public void GoBack()
    {
        if (PopBack() is not { } back) return;
        if (back.File == null || DocumentPath() is { } p && string.Equals(back.File, p, StringComparison.OrdinalIgnoreCase)) GoToOffset(back.Offset);
        else NavigateToFile?.Invoke(this, new NavigationEventArgs(new DtsLocation(back.File, back.Offset, 0), isBack: true));
    }

    /// <summary>F12: the definition of the label, path, macro or include under the caret.</summary>
    public void GoToDefinition() => GoToDefinition(_editor.CaretOffset);

    private void GoToDefinition(int offset)
    {
        DtsLocation? loc;
        try
        {
            loc = DtsLanguage.FindDefinition(Model, offset, Index);
        }
        catch (Exception)
        {
            return;
        }
        if (loc == null)
        {
            SystemSounds();
            return;
        }
        var path = DocumentPath();
        if (loc.File == null || path != null && string.Equals(System.IO.Path.GetFullPath(loc.File), System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            PushBack(path, _editor.CaretOffset);
            GoToOffset(loc.Offset, loc.Length);
            return;
        }
        NavigateToFile?.Invoke(this, new NavigationEventArgs(loc));
    }

    private static void SystemSounds() => System.Media.SystemSounds.Beep.Play();

    /// <summary>The definitions and references of the label under the caret in this document.</summary>
    public List<(TextSpan Span, bool IsDefinition)>? FindReferences(out string? label)
    {
        label = DtsLanguage.LabelAt(Model, _editor.CaretOffset);
        return label == null ? null : DtsLanguage.FindOccurrences(Model, label);
    }

    // ------------------------------------------------------------------ find / replace

    /// <summary>Finds and selects the next occurrence. Returns false if not found.</summary>
    public bool Find(string what, bool matchCase, bool backwards = false)
    {
        if (string.IsNullOrEmpty(what)) return false;
        var text = _editor.Text;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int idx;
        if (!backwards)
        {
            int from = _editor.SelectionStart + _editor.SelectionLength;
            idx = from <= text.Length ? text.IndexOf(what, from, cmp) : -1;
            if (idx < 0) idx = text.IndexOf(what, 0, cmp);
        }
        else
        {
            int from = _editor.SelectionStart - 1;
            idx = from >= 0 ? text.LastIndexOf(what, from, cmp) : -1;
            if (idx < 0) idx = text.LastIndexOf(what, cmp);
        }
        if (idx < 0) return false;
        GoToOffset(idx, what.Length);
        return true;
    }

    /// <summary>Replaces the current match (if selected) and finds the next one.</summary>
    public bool ReplaceNext(string what, string with, bool matchCase)
    {
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (_editor.SelectionLength == what.Length && string.Equals(_editor.SelectedText, what, cmp))
            _editor.Document.Replace(_editor.SelectionStart, _editor.SelectionLength, with);
        return Find(what, matchCase);
    }

    public int ReplaceAll(string what, string with, bool matchCase)
    {
        if (string.IsNullOrEmpty(what)) return 0;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var text = _editor.Text;
        var hits = new List<int>();
        for (int i = text.IndexOf(what, 0, cmp); i >= 0; i = text.IndexOf(what, i + what.Length, cmp)) hits.Add(i);
        if (hits.Count == 0) return 0;
        var doc = _editor.Document;
        doc.BeginUpdate(); // one undo step
        try
        {
            for (int k = hits.Count - 1; k >= 0; k--) doc.Replace(hits[k], what.Length, with);
        }
        finally
        {
            doc.EndUpdate();
        }
        return hits.Count;
    }

    // ------------------------------------------------------------------ diagnostics

    /// <summary>Shows diagnostics: a squiggle under the token at each position and a mark in the margin.</summary>
    public void SetDiagnostics(IEnumerable<EditorDiagnostic> diagnostics)
    {
        _markers.Clear();
        var doc = _editor.Document;
        foreach (var d in diagnostics)
        {
            if (d.Line < 1 || d.Line > doc.LineCount) continue;
            var line = doc.GetLineByNumber(d.Line);
            int offset = line.Offset + Math.Clamp(d.Column - 1, 0, line.Length);
            int length = TokenLength(doc, offset, line.EndOffset);
            if (length == 0)
            {
                // at the end of a line: mark the line's last character
                if (line.Length == 0) continue;
                offset = Math.Max(line.Offset, line.EndOffset - 1);
                length = 1;
            }
            _markers.Add(new DiagnosticMarker(offset, length, d.Severity, d.Message));
        }
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        _diagnosticMargin.InvalidateVisual();
    }

    /// <summary>F8 / Shift+F8: the next (or previous) diagnostic after the caret, wrapping around.</summary>
    public bool GoToNextDiagnostic(bool backwards = false)
    {
        var all = _markers.OrderBy(m => m.StartOffset).ToList();
        if (all.Count == 0) return false;
        int caret = _editor.CaretOffset;
        var next = backwards
            ? all.LastOrDefault(m => m.StartOffset < caret - (_editor.SelectionLength > 0 ? _editor.SelectionLength : 0)) ?? all[^1]
            : all.FirstOrDefault(m => m.StartOffset > caret - (_editor.SelectionLength > 0 ? _editor.SelectionLength : 0)) ?? all[0];
        GoToOffset(next.StartOffset, next.Length);
        return true;
    }

    /// <summary>Old name: underlines whole lines.</summary>
    public void MarkLines(IEnumerable<int> errorLines, IEnumerable<int> warningLines) =>
        SetDiagnostics(errorLines.Select(l => new EditorDiagnostic(l, 1, DtsSeverity.Error, ""))
            .Concat(warningLines.Select(l => new EditorDiagnostic(l, 1, DtsSeverity.Warning, ""))));

    public void MarkErrorLines(IEnumerable<int> oneBasedLines) => MarkLines(oneBasedLines, []);

    private static int TokenLength(TextDocument doc, int offset, int lineEnd)
    {
        if (offset >= lineEnd) return 0;
        char c = doc.GetCharAt(offset);
        int e = offset;
        if (c == '"')
        {
            e++;
            while (e < lineEnd && doc.GetCharAt(e) != '"') e++;
            return Math.Min(lineEnd, e + 1) - offset;
        }
        if (c == '&' || DtsLexer.IsNameChar(c))
        {
            e++;
            while (e < lineEnd && (DtsLexer.IsNameChar(doc.GetCharAt(e)) || doc.GetCharAt(e) == ':')) e++;
            return e - offset;
        }
        return 1;
    }

    // ------------------------------------------------------------------ folding

    private void UpdateFoldings(DtsSourceModel model)
    {
        var len = _editor.Document.TextLength;
        var list = model.FoldRegions
            .Where(f => f.End <= len)
            .Select(f => new NewFolding(f.Start, f.End) { Name = f.Placeholder })
            .OrderBy(f => f.StartOffset)
            .ToList();
        _folding.UpdateFoldings(list, -1);
    }

    public void FoldAll(bool folded)
    {
        foreach (var f in _folding.AllFoldings)
        {
            // keep the top-level nodes open when folding: their children fold
            if (folded && _folding.GetFoldingsContaining(f.StartOffset).Count(x => x != f && x.StartOffset < f.StartOffset) == 0
                && Model.TopNodes.Any(n => n.OpenBrace == f.StartOffset))
                continue;
            f.IsFolded = folded;
        }
    }

    /// <summary>Folds or unfolds the innermost region around the caret.</summary>
    public void FoldCurrent(bool folded)
    {
        int caret = _editor.CaretOffset;
        var inner = _folding.GetFoldingsContaining(caret).OrderByDescending(f => f.StartOffset).FirstOrDefault()
                    ?? _folding.GetFoldingsAt(Math.Max(0, _editor.Document.GetLineByOffset(caret).EndOffset - 1)).FirstOrDefault();
        if (inner != null) inner.IsFolded = folded;
    }

    // ------------------------------------------------------------------ caret decorations

    private void UpdateCaretDecorations()
    {
        int caret = _editor.CaretOffset;
        // while typing the offsets of the last parse are stale: the background parse redraws these
        if (CurrentModel is not { } model)
        {
            if (_brackets.Pair != null || _occurrences.Spans.Count > 0)
            {
                _brackets.Pair = null;
                _occurrences.Spans = [];
                _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
            }
            return;
        }
        _brackets.Pair = model.MatchingBracket(caret) is { } p ? (p.Bracket, p.Match) : null;
        var label = DtsLanguage.LabelAt(model, caret);
        _occurrences.Spans = label == null ? [] : DtsLanguage.FindOccurrences(model, label).Select(o => o.Span).ToList();
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    // ------------------------------------------------------------------ completion

    /// <summary>Ctrl+Space: completions at the caret.</summary>
    public void ShowCompletion(bool explicitly = true)
    {
        if (_completion != null) return;
        DtsCompletionResult? result;
        try
        {
            result = DtsLanguage.Complete(Model, _editor.CaretOffset, Index, CompileOptions(), DocumentPath());
        }
        catch (Exception)
        {
            return;
        }
        if (result == null || result.Items.Count == 0) return;
        // typing: only offer what the prefix can still match
        if (!explicitly && !result.Items.Any(i => i.Text.StartsWith(result.Prefix, StringComparison.OrdinalIgnoreCase) || i.InsertText.StartsWith(result.Prefix, StringComparison.OrdinalIgnoreCase)))
            return;
        var window = new CompletionWindow(_editor.TextArea)
        {
            StartOffset = result.Start,
            EndOffset = _editor.CaretOffset,
            CloseAutomatically = true,
            CloseWhenCaretAtBeginning = true,
            MinWidth = 320,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 320,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            BorderThickness = new Thickness(1),
        };
        window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        window.CompletionList.ListBox.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.CompletionList.ListBox.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        window.CompletionList.ListBox.BorderThickness = new Thickness(0);
        window.CompletionList.IsFiltering = true;
        var data = window.CompletionList.CompletionData;
        foreach (var item in result.Items) data.Add(new DtsCompletionData(item, this));
        window.Closed += (_, _) => _completion = null;
        _completion = window;
        window.Show();
        if (result.Prefix.Length > 0) window.CompletionList.SelectItem(result.Prefix);
        // nothing fits what is typed: no empty list
        if (window.CompletionList.ListBox.Items.Count == 0)
        {
            window.Close();
            if (explicitly) SystemSounds();
        }
    }

    private void OnTextEntering(object sender, TextCompositionEventArgs e)
    {
        if (_completion != null && e.Text.Length > 0)
        {
            char c = e.Text[0];
            // characters that end a completion: insert the selected item first
            if (c is ';' or '=' or '>' or '{' or ',' or ')')
                _completion.CompletionList.RequestInsertion(e);
        }
    }

    private void OnTextEntered(object sender, TextCompositionEventArgs e)
    {
        if (_completion != null)
        {
            // nothing matches what was typed: no empty list
            var window = _completion;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_completion == window && window.CompletionList.ListBox.Items.Count == 0) window.Close();
            });
        }
        if (e.Text.Length != 1) return;
        char c = e.Text[0];
        if (c == '}') ReindentClosingBrace();
        if (!AutoCompletion || _completion != null) return;
        int caret = _editor.CaretOffset;
        var doc = _editor.Document;
        // triggers: a reference, a keyword, a directive at the line start, an include path, a string value
        bool trigger = c is '&' or '"' || c == '<' && InIncludePath(caret) || c == '/' && (WordStart(caret - 1) || InIncludePath(caret))
                       || c == '#' && LineBlankBefore(caret - 1);
        if (!trigger && (char.IsAsciiLetter(c) || c == '_' || c == '-'))
        {
            // the second character of a word
            int s = caret;
            while (s > 0 && DtsLexer.IsNameChar(doc.GetCharAt(s - 1))) s--;
            trigger = caret - s == 2 || s > 0 && doc.GetCharAt(s - 1) == '&' && caret - s == 1;
        }
        if (!trigger) return;
        int version = _version;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            // typed on meanwhile (fast typing, a busy UI thread): only if the caret is still in the same word
            if (_version != version && !StillInWord(caret)) return;
            ShowCompletion(explicitly: c is '&' or '#' or '"' or '<' or '/');
        });
    }

    /// <summary>Whether only name characters were typed between the offset and the caret.</summary>
    private bool StillInWord(int from)
    {
        int caret = _editor.CaretOffset;
        var doc = _editor.Document;
        if (caret < from || caret - from > 128 || caret > doc.TextLength) return false;
        for (int i = from; i < caret; i++)
            if (!DtsLexer.IsNameChar(doc.GetCharAt(i))) return false;
        return true;
    }

    private bool InIncludePath(int caret)
    {
        var line = _editor.Document.GetLineByOffset(caret);
        var text = _editor.Document.GetText(line.Offset, caret - line.Offset).TrimStart();
        return text.StartsWith("#include", StringComparison.Ordinal) || text.StartsWith("/include/", StringComparison.Ordinal);
    }

    private bool WordStart(int offset) => offset == 0 || !DtsLexer.IsNameChar(_editor.Document.GetCharAt(offset - 1));

    private bool LineBlankBefore(int offset)
    {
        var line = _editor.Document.GetLineByOffset(offset);
        return _editor.Document.GetText(line.Offset, offset - line.Offset).Trim().Length == 0;
    }

    // ------------------------------------------------------------------ hover

    private void OnMouseHover(object sender, MouseEventArgs e)
    {
        var view = _editor.TextArea.TextView;
        var pos = view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset);
        if (pos == null) return;
        int offset = _editor.Document.GetOffset(pos.Value.Location);
        if (HoverText(offset) is not { } text) return;
        var block = new TextBlock { Text = text, MaxWidth = 720, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        _toolTip.Content = block;
        _toolTip.PlacementTarget = view;
        var p = e.GetPosition(view);
        _toolTip.HorizontalOffset = p.X + 12;
        _toolTip.VerticalOffset = p.Y + 18;
        _toolTip.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>The diagnostics and the help for the symbol at the offset, or null.</summary>
    internal string? HoverText(int offset)
    {
        var lines = new List<string>();
        foreach (var m in _markers.FindSegmentsContaining(offset))
            if (m.Message.Length > 0) lines.Add((m.Severity == DtsSeverity.Error ? "✖ " : "⚠ ") + m.Message);
        try
        {
            if (DtsLanguage.Hover(Model, offset, Index, DocumentPath()) is { } help)
            {
                if (lines.Count > 0) lines.Add("");
                lines.Add(help);
            }
        }
        catch (Exception)
        {
            // hover help is optional
        }
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    // ------------------------------------------------------------------ keys and mouse

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (mods == ModifierKeys.Control && key == Key.Space)
        {
            ShowCompletion();
            e.Handled = true;
        }
        else if (key == Key.F8 && mods is ModifierKeys.None or ModifierKeys.Shift)
        {
            GoToNextDiagnostic(mods == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.None && key == Key.F12)
        {
            GoToDefinition();
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Alt && key == Key.Left)
        {
            GoBack();
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && key is Key.OemQuestion or Key.Divide)
        {
            ToggleComment();
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && key == Key.D)
        {
            DuplicateLines();
            e.Handled = true;
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.K)
        {
            DeleteLines();
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Alt && key is Key.Up or Key.Down)
        {
            MoveLines(key == Key.Up ? -1 : 1);
            e.Handled = true;
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.OemOpenBrackets or Key.OemCloseBrackets)
        {
            FoldCurrent(key == Key.OemOpenBrackets);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.None && key == Key.Enter && _completion == null)
        {
            if (TryExpandBraces()) e.Handled = true;
        }
    }

    /// <summary>Enter: a new line, with "};" when it opens a node.</summary>
    internal void InsertNewLine()
    {
        if (!TryExpandBraces()) _editor.TextArea.PerformTextInput("\n");
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        var view = _editor.TextArea.TextView;
        var pos = view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset);
        if (pos == null) return;
        int offset = _editor.Document.GetOffset(pos.Value.Location);
        _editor.CaretOffset = offset;
        GoToDefinition(offset);
        e.Handled = true;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        ZoomRequested?.Invoke(this, e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ line commands

    private (DocumentLine First, DocumentLine Last) SelectedLines()
    {
        var doc = _editor.Document;
        int start = _editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset;
        int end = _editor.SelectionLength > 0 ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset;
        var first = doc.GetLineByOffset(start);
        var last = doc.GetLineByOffset(end);
        // a selection that ends at the start of a line does not include that line
        if (_editor.SelectionLength > 0 && last.Offset == end && last.LineNumber > first.LineNumber) last = last.PreviousLine;
        return (first, last);
    }

    /// <summary>Ctrl+/: "// " in front of the selected lines, or removes it when all have it.</summary>
    public void ToggleComment()
    {
        var doc = _editor.Document;
        var (first, last) = SelectedLines();
        var lines = new List<DocumentLine>();
        for (var l = first; l != null; l = l.NextLine)
        {
            lines.Add(l);
            if (l == last) break;
        }
        var texts = lines.Select(l => doc.GetText(l)).ToList();
        bool allCommented = texts.Where(t => t.Trim().Length > 0).All(t => t.TrimStart().StartsWith("//", StringComparison.Ordinal));
        int indent = texts.Where(t => t.Trim().Length > 0).Select(t => t.Length - t.TrimStart().Length).DefaultIfEmpty(0).Min();
        doc.BeginUpdate();
        try
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var t = texts[i];
                if (t.Trim().Length == 0) continue;
                if (allCommented)
                {
                    int at = t.IndexOf("//", StringComparison.Ordinal);
                    int len = at + 2 < t.Length && t[at + 2] == ' ' ? 3 : 2;
                    doc.Remove(lines[i].Offset + at, len);
                }
                else
                {
                    doc.Insert(lines[i].Offset + indent, "// ");
                }
            }
        }
        finally
        {
            doc.EndUpdate();
        }
    }

    /// <summary>Ctrl+D: a copy of the selection, or of the current line(s).</summary>
    public void DuplicateLines()
    {
        var doc = _editor.Document;
        if (_editor.SelectionLength > 0 && !_editor.SelectedText.Contains('\n'))
        {
            int end = _editor.SelectionStart + _editor.SelectionLength;
            var t = _editor.SelectedText;
            doc.Insert(end, t);
            _editor.Select(end, t.Length);
            return;
        }
        var (first, last) = SelectedLines();
        var block = doc.GetText(first.Offset, last.EndOffset - first.Offset);
        var nl = last.DelimiterLength > 0 ? doc.GetText(last.EndOffset, last.DelimiterLength) : Environment.NewLine;
        int caretShift = block.Length + nl.Length;
        int caret = _editor.CaretOffset;
        doc.Insert(last.EndOffset, nl + block);
        _editor.CaretOffset = Math.Min(doc.TextLength, caret + caretShift);
    }

    /// <summary>Ctrl+Shift+K: deletes the current line(s).</summary>
    public void DeleteLines()
    {
        var doc = _editor.Document;
        var (first, last) = SelectedLines();
        int start = first.Offset;
        int end = last.EndOffset + last.DelimiterLength;
        if (last.DelimiterLength == 0 && first.PreviousLine is { } prev) start = prev.EndOffset;
        doc.Remove(start, end - start);
    }

    /// <summary>Alt+Up / Alt+Down: moves the current line(s).</summary>
    public void MoveLines(int direction)
    {
        var doc = _editor.Document;
        var (first, last) = SelectedLines();
        var neighbour = direction < 0 ? first.PreviousLine : last.NextLine;
        if (neighbour == null) return;
        int caretInBlock = _editor.CaretOffset - first.Offset;
        int selStart = _editor.SelectionStart - first.Offset, selLen = _editor.SelectionLength;
        var block = doc.GetText(first.Offset, last.EndOffset - first.Offset);
        var other = doc.GetText(neighbour);
        var nl = (direction < 0 ? neighbour : last).DelimiterLength > 0
            ? doc.GetText((direction < 0 ? neighbour : last).EndOffset, (direction < 0 ? neighbour : last).DelimiterLength)
            : Environment.NewLine;
        doc.BeginUpdate();
        try
        {
            if (direction < 0)
            {
                int start = neighbour.Offset;
                doc.Replace(start, last.EndOffset - start, block + nl + other);
                Restore(start);
            }
            else
            {
                int start = first.Offset;
                doc.Replace(start, neighbour.EndOffset - start, other + nl + block);
                Restore(start + other.Length + nl.Length);
            }
        }
        finally
        {
            doc.EndUpdate();
        }

        void Restore(int blockStart)
        {
            if (selLen > 0) _editor.Select(blockStart + selStart, selLen);
            _editor.CaretOffset = Math.Clamp(blockStart + caretInBlock, 0, doc.TextLength);
        }
    }

    /// <summary>Enter right after "{" with more '{' than '}' in the text: the closing "};" goes on its own line.</summary>
    private bool TryExpandBraces()
    {
        var doc = _editor.Document;
        int caret = _editor.CaretOffset;
        if (_editor.SelectionLength > 0 || caret == 0) return false;
        var line = doc.GetLineByOffset(caret);
        var before = doc.GetText(line.Offset, caret - line.Offset);
        var after = doc.GetText(caret, line.EndOffset - caret);
        if (!before.TrimEnd().EndsWith('{') || after.Trim().Length > 0) return false;
        var model = DtsSourceModel.Parse(doc.Text);
        int opens = 0, closes = 0;
        foreach (var t in model.Tokens)
            if (t.Type == DtsTokenType.Punct && t.Length == 1)
            {
                char c = doc.GetCharAt(t.Start);
                if (c == '{') opens++;
                else if (c == '}') closes++;
            }
        if (opens <= closes) return false;
        var indent = before[..(before.Length - before.TrimStart().Length)];
        var nl = line.DelimiterLength > 0 ? doc.GetText(line.EndOffset, line.DelimiterLength) : Environment.NewLine;
        doc.Insert(caret, nl + indent + "\t" + nl + indent + "};");
        _editor.CaretOffset = caret + nl.Length + indent.Length + 1;
        return true;
    }

    /// <summary>A '}' typed on an empty line goes to the indentation of the line with its '{'.</summary>
    private void ReindentClosingBrace()
    {
        var doc = _editor.Document;
        int caret = _editor.CaretOffset;
        var line = doc.GetLineByOffset(caret);
        var text = doc.GetText(line.Offset, caret - line.Offset);
        if (text.Trim() != "}") return;
        int depth = 0;
        var model = DtsSourceModel.Parse(doc.GetText(0, caret - 1));
        for (int i = model.Tokens.Count - 1; i >= 0; i--)
        {
            var t = model.Tokens[i];
            if (t.Type != DtsTokenType.Punct || t.Length != 1) continue;
            char c = doc.GetCharAt(t.Start);
            if (c == '}') depth++;
            else if (c == '{')
            {
                if (depth > 0)
                {
                    depth--;
                    continue;
                }
                var open = doc.GetLineByOffset(t.Start);
                var openText = doc.GetText(open);
                var indent = openText[..(openText.Length - openText.TrimStart().Length)];
                doc.Replace(line.Offset, caret - line.Offset, indent + "}");
                return;
            }
        }
    }

    // ------------------------------------------------------------------ theme

    private void UpdatePalette()
    {
        bool dark = ThemeService.IsDark;
        var text = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? (dark ? Brushes.White : Brushes.Black);
        _editor.Foreground = text;
        _editor.LineNumbersForeground = TryFindResource("TextFillColorTertiaryBrush") as Brush ?? Brushes.Gray;
        var accent = TryFindResource("SystemAccentColorPrimaryBrush") as SolidColorBrush;
        var accentColor = accent?.Color ?? Color.FromRgb(0x00, 0x78, 0xD4);
        _editor.TextArea.SelectionBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, accentColor.R, accentColor.G, accentColor.B)));
        _editor.TextArea.SelectionForeground = null;
        _editor.TextArea.SelectionBorder = null;
        _editor.TextArea.SelectionCornerRadius = 2;
        _editor.TextArea.Caret.CaretBrush = text;
        var view = _editor.TextArea.TextView;
        view.CurrentLineBackground = Freeze(new SolidColorBrush(dark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x10, 0x00, 0x00, 0x00)));
        view.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        _colorizer.SetPalette(dark, text);
        _brackets.Brush = Freeze(new SolidColorBrush(dark ? Color.FromArgb(0x50, 0x90, 0xC8, 0xFF) : Color.FromArgb(0x40, 0x00, 0x60, 0xC0)));
        _occurrences.Brush = Freeze(new SolidColorBrush(dark ? Color.FromArgb(0x40, 0xFF, 0xD8, 0x60) : Color.FromArgb(0x40, 0xF0, 0xC0, 0x00)));
        foreach (var m in _editor.TextArea.LeftMargins.OfType<LineNumberMargin>()) m.Margin = new Thickness(4, 0, 6, 0);
        if (_folding != null)
        {
            var markerBrush = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
            foreach (var fm in _editor.TextArea.LeftMargins.OfType<FoldingMargin>())
            {
                fm.FoldingMarkerBrush = markerBrush;
                fm.FoldingMarkerBackgroundBrush = Brushes.Transparent;
                fm.SelectedFoldingMarkerBrush = text;
                fm.SelectedFoldingMarkerBackgroundBrush = Brushes.Transparent;
            }
        }
        view.Redraw();
    }

    internal static Brush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    internal bool Highlighting => _highlighting;

    // ---- for the UI tests
    internal int FoldingCount => _folding.AllFoldings.Count();
    internal int FoldedCount => _folding.AllFoldings.Count(f => f.IsFolded);
    internal CompletionWindow? CompletionWindow => _completion;
    internal IReadOnlyList<string> CompletionTexts => _completion?.CompletionList.CompletionData.Select(d => d.Text).ToList() ?? [];
    internal int MarkerCount => _markers.Count;
    internal bool LineStartsInComment(int line) => _colorizer.StartsInComment(_editor.Document, line);
    internal (int A, int B)? HighlightedBrackets => _brackets.Pair;
    internal int OccurrenceCount => _occurrences.Spans.Count;
}

// ====================================================================== highlighting

/// <summary>Token categories used by the DTS syntax highlighter.</summary>
public enum DtsTokenKind
{
    Text,
    Comment,
    String,
    Number,
    Keyword,
    Preprocessor,
    Label,
    Reference,
    Property,
    Node,
    Constant,
    Punctuation,
}

public readonly record struct DtsToken(int Start, int Length, DtsTokenKind Kind);

/// <summary>Line-based DTS / ITS tokenizer for syntax highlighting.</summary>
public static class DtsHighlighter
{
    private static readonly HashSet<string> Directives =
        ["include", "include_next", "define", "undef", "if", "ifdef", "ifndef", "elif", "else", "endif", "error", "warning", "pragma", "line"];

    private static bool IsNameChar(char c) => DtsLexer.IsNameChar(c);

    public static List<DtsToken> Tokenize(string line, ref bool inComment)
    {
        var list = new List<DtsToken>();
        int i = 0;
        int n = line.Length;

        if (inComment)
        {
            int end = line.IndexOf("*/", StringComparison.Ordinal);
            if (end < 0)
            {
                if (n > 0) list.Add(new DtsToken(0, n, DtsTokenKind.Comment));
                return list;
            }
            list.Add(new DtsToken(0, end + 2, DtsTokenKind.Comment));
            i = end + 2;
            inComment = false;
        }

        // preprocessor directive line
        int firstNonWs = 0;
        while (firstNonWs < n && char.IsWhiteSpace(line[firstNonWs])) firstNonWs++;
        if (i <= firstNonWs && firstNonWs < n && line[firstNonWs] == '#')
        {
            int w = firstNonWs + 1;
            while (w < n && line[w] == ' ') w++;
            int ws = w;
            while (w < n && char.IsAsciiLetter(line[w])) w++;
            if (Directives.Contains(line[ws..w]))
            {
                int cmt = line.IndexOf("//", w, StringComparison.Ordinal);
                int end = cmt < 0 ? n : cmt;
                list.Add(new DtsToken(firstNonWs, w - firstNonWs, DtsTokenKind.Preprocessor));
                if (end > w) AddRestOfDirective(line, w, end, list);
                if (cmt >= 0) list.Add(new DtsToken(cmt, n - cmt, DtsTokenKind.Comment));
                return list;
            }
        }

        while (i < n)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < n && line[i + 1] == '/')
            {
                list.Add(new DtsToken(i, n - i, DtsTokenKind.Comment));
                return list;
            }
            if (c == '/' && i + 1 < n && line[i + 1] == '*')
            {
                int end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    list.Add(new DtsToken(i, n - i, DtsTokenKind.Comment));
                    inComment = true;
                    return list;
                }
                list.Add(new DtsToken(i, end + 2 - i, DtsTokenKind.Comment));
                i = end + 2;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                int j = i + 1;
                while (j < n && line[j] != c)
                {
                    if (line[j] == '\\') j++;
                    j++;
                }
                j = Math.Min(n, j + 1);
                list.Add(new DtsToken(i, j - i, DtsTokenKind.String));
                i = j;
                continue;
            }
            if (c == '/' && i + 1 < n && char.IsAsciiLetter(line[i + 1]))
            {
                int j = i + 1;
                while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '-')) j++;
                if (j < n && line[j] == '/')
                {
                    list.Add(new DtsToken(i, j + 1 - i, DtsTokenKind.Keyword));
                    i = j + 1;
                    continue;
                }
            }
            if (c == '&')
            {
                int j = i + 1;
                if (j < n && line[j] == '{')
                {
                    int end = line.IndexOf('}', j);
                    j = end < 0 ? n : end + 1;
                }
                else
                {
                    while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '_')) j++;
                }
                list.Add(new DtsToken(i, j - i, j - i > 1 ? DtsTokenKind.Reference : DtsTokenKind.Punctuation));
                i = j;
                continue;
            }
            if (char.IsAsciiDigit(c))
            {
                int j = i;
                while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '_')) j++;
                list.Add(new DtsToken(i, j - i, DtsTokenKind.Number));
                i = j;
                continue;
            }
            if (IsNameChar(c))
            {
                int j = i;
                while (j < n && IsNameChar(line[j])) j++;
                var word = line[i..j];
                int k = j;
                while (k < n && (line[k] == ' ' || line[k] == '\t')) k++;
                char next = k < n ? line[k] : '\0';
                DtsTokenKind kind;
                if (j < n && line[j] == ':' && (j + 1 >= n || line[j + 1] != ':') && IsLabel(word))
                {
                    list.Add(new DtsToken(i, j + 1 - i, DtsTokenKind.Label));
                    i = j + 1;
                    continue;
                }
                if (next == '{') kind = DtsTokenKind.Node;
                else if (next is '=' or ';') kind = DtsTokenKind.Property;
                else if (IsConstant(word)) kind = DtsTokenKind.Constant;
                else kind = DtsTokenKind.Text;
                list.Add(new DtsToken(i, j - i, kind));
                i = j;
                continue;
            }
            list.Add(new DtsToken(i, 1, DtsTokenKind.Punctuation));
            i++;
        }
        return list;
    }

    private static void AddRestOfDirective(string line, int start, int end, List<DtsToken> list)
    {
        int i = start;
        while (i < end)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '"' || c == '<')
            {
                char close = c == '"' ? '"' : '>';
                int j = line.IndexOf(close, i + 1);
                j = j < 0 || j >= end ? end : j + 1;
                list.Add(new DtsToken(i, j - i, DtsTokenKind.String));
                i = j;
                continue;
            }
            int s = i;
            while (i < end && !char.IsWhiteSpace(line[i])) i++;
            var word = line[s..i];
            list.Add(new DtsToken(s, i - s, char.IsAsciiDigit(word[0]) ? DtsTokenKind.Number : IsConstant(word) ? DtsTokenKind.Constant : DtsTokenKind.Text));
        }
    }

    private static bool IsLabel(string w) =>
        w.Length > 0 && (char.IsAsciiLetter(w[0]) || w[0] == '_') && w.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool IsConstant(string w) =>
        w.Length > 1 && w.Any(char.IsAsciiLetter) && w.All(ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_');

    /// <summary>For every line (split on '\n'), whether it starts inside a block comment.</summary>
    public static List<bool> ComputeCommentStates(string text)
    {
        var states = new List<bool> { false };
        bool inComment = false;
        foreach (var line in text.Split('\n'))
        {
            inComment = CommentStateAfter(line, inComment);
            states.Add(inComment);
        }
        states.RemoveAt(states.Count - 1);
        return states;
    }

    /// <summary>Whether a line that starts inside a block comment (or not) ends inside one.</summary>
    public static bool CommentStateAfter(string line, bool inComment)
    {
        bool inString = false;
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inComment = false;
                    i++;
                }
                continue;
            }
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == quote) inString = false;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
            }
            else if (c == '/' && i + 1 < line.Length)
            {
                if (line[i + 1] == '*')
                {
                    inComment = true;
                    i++;
                }
                else if (line[i + 1] == '/')
                {
                    return false; // a line comment: the rest of the line
                }
            }
        }
        return inComment;
    }
}

/// <summary>Colors each visible line with <see cref="DtsHighlighter"/>.</summary>
internal sealed class DtsColorizer(CodeEditor owner) : DocumentColorizingTransformer
{
    private readonly Dictionary<DtsTokenKind, Brush> _brushes = [];

    // whether each line starts inside a block comment: known for the first _valid lines, worked out
    // further only as far as a drawn line needs (typing costs the lines from the edit to the screen)
    private readonly List<bool> _starts = [];
    private int _valid;

    /// <summary>
    /// A change: the lines after the changed one need their comment state again. True when the change
    /// can move comment boundaries (the lines below on the screen must be drawn again).
    /// </summary>
    public bool Invalidate(TextDocument doc, DocumentChangeEventArgs e)
    {
        // the start of the changed line depends only on the text before it
        var line = doc.GetLineByOffset(Math.Clamp(e.Offset, 0, doc.TextLength));
        _valid = Math.Min(_valid, line.LineNumber);
        return Affects(e.RemovedText) || Affects(e.InsertedText);

        static bool Affects(ITextSource t)
        {
            if (t.TextLength > 4096) return true; // a new document or a paste: draw again anyway
            for (int i = 0; i < t.TextLength; i++)
                if (t.GetCharAt(i) is '/' or '*' or '"' or '\'' or '\\') return true;
            return false;
        }
    }

    public void Reset() => _valid = 0;

    public bool StartsInComment(TextDocument doc, int lineNumber)
    {
        if (_valid == 0)
        {
            if (_starts.Count == 0) _starts.Add(false);
            _starts[0] = false;
            _valid = 1;
        }
        while (_valid < lineNumber)
        {
            bool after = DtsHighlighter.CommentStateAfter(doc.GetText(doc.GetLineByNumber(_valid)), _starts[_valid - 1]);
            if (_starts.Count <= _valid) _starts.Add(after);
            else _starts[_valid] = after;
            _valid++;
        }
        return _starts[lineNumber - 1];
    }

    public void SetPalette(bool dark, Brush text)
    {
        Brush B(string light, string darkColor) => CodeEditor.Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkColor : light)));
        _brushes[DtsTokenKind.Comment] = B("#008000", "#6A9955");
        _brushes[DtsTokenKind.String] = B("#A31515", "#CE9178");
        _brushes[DtsTokenKind.Number] = B("#098658", "#B5CEA8");
        _brushes[DtsTokenKind.Keyword] = B("#AF00DB", "#C586C0");
        _brushes[DtsTokenKind.Preprocessor] = B("#0000FF", "#569CD6");
        _brushes[DtsTokenKind.Label] = B("#267F99", "#4EC9B0");
        _brushes[DtsTokenKind.Reference] = B("#0070C1", "#4FC1FF");
        _brushes[DtsTokenKind.Property] = B("#001080", "#9CDCFE");
        _brushes[DtsTokenKind.Node] = B("#795E26", "#DCDCAA");
        _brushes[DtsTokenKind.Constant] = B("#0070C1", "#4FC1FF");
        _brushes[DtsTokenKind.Text] = text;
        _brushes[DtsTokenKind.Punctuation] = text;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!owner.Highlighting) return;
        var doc = CurrentContext.Document;
        bool inComment = StartsInComment(doc, line.LineNumber);
        var text = doc.GetText(line);
        foreach (var tok in DtsHighlighter.Tokenize(text, ref inComment))
        {
            if (tok.Kind is DtsTokenKind.Text or DtsTokenKind.Punctuation) continue;
            if (!_brushes.TryGetValue(tok.Kind, out var brush)) continue;
            int start = line.Offset + tok.Start;
            int end = Math.Min(line.EndOffset, start + tok.Length);
            if (end <= start) continue;
            ChangeLinePart(start, end, e =>
            {
                e.TextRunProperties.SetForegroundBrush(brush);
                if (tok.Kind == DtsTokenKind.Comment)
                    e.TextRunProperties.SetTypeface(new Typeface(e.TextRunProperties.Typeface.FontFamily, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal));
            });
        }
    }
}

// ====================================================================== renderers and margins

internal sealed class BracketRenderer : IBackgroundRenderer
{
    public (int A, int B)? Pair { get; set; }
    public Brush Brush { get; set; } = Brushes.LightBlue;

    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (Pair is not { } p || textView.Document == null) return;
        int len = textView.Document.TextLength;
        foreach (var o in new[] { p.A, p.B })
        {
            if (o < 0 || o >= len) continue;
            var b = new BackgroundGeometryBuilder { CornerRadius = 2 };
            b.AddSegment(textView, new TextSegment { StartOffset = o, Length = 1 });
            if (b.CreateGeometry() is { } g) dc.DrawGeometry(Brush, null, g);
        }
    }
}

internal sealed class OccurrenceRenderer : IBackgroundRenderer
{
    public List<TextSpan> Spans { get; set; } = [];
    public Brush Brush { get; set; } = Brushes.Khaki;

    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (Spans.Count < 2 || textView.Document == null) return; // a lone occurrence is no news
        int len = textView.Document.TextLength;
        var b = new BackgroundGeometryBuilder { CornerRadius = 2 };
        foreach (var s in Spans)
            if (s.End <= len) b.AddSegment(textView, new TextSegment { StartOffset = s.Start, Length = s.Length });
        if (b.CreateGeometry() is { } g) dc.DrawGeometry(Brush, null, g);
    }
}

internal sealed class DiagnosticMarker : TextSegment
{
    public DiagnosticMarker(int offset, int length, DtsSeverity severity, string message)
    {
        StartOffset = offset;
        Length = length;
        Severity = severity;
        Message = message;
    }

    public DtsSeverity Severity { get; }
    public string Message { get; }
}

internal static class DiagnosticPens
{
    public static readonly Pen Error = Create(Color.FromRgb(0xE5, 0x39, 0x35));
    public static readonly Pen Warning = Create(Color.FromRgb(0xE0, 0x9B, 0x16));

    private static Pen Create(Color c)
    {
        var p = new Pen(new SolidColorBrush(c), 1.3);
        p.Freeze();
        return p;
    }
}

/// <summary>Wavy underlines under diagnostics.</summary>
internal sealed class DiagnosticRenderer(TextSegmentCollection<DiagnosticMarker> markers) : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (!textView.VisualLinesValid || textView.VisualLines.Count == 0) return;
        int start = textView.VisualLines[0].FirstDocumentLine.Offset;
        int end = textView.VisualLines[^1].LastDocumentLine.EndOffset;
        foreach (var m in markers.FindOverlappingSegments(start, end - start).OrderBy(m => m.Severity))
        {
            var pen = m.Severity == DtsSeverity.Error ? DiagnosticPens.Error : DiagnosticPens.Warning;
            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, m))
            {
                double y = r.Bottom - 1;
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(r.Left, y), false, false);
                    bool up = true;
                    for (double x = r.Left + 2; x <= Math.Max(r.Right, r.Left + 6); x += 2)
                    {
                        ctx.LineTo(new Point(x, up ? y - 2 : y), true, false);
                        up = !up;
                    }
                }
                geo.Freeze();
                dc.DrawGeometry(null, pen, geo);
            }
        }
    }
}

/// <summary>A dot in front of every line with a diagnostic.</summary>
internal sealed class DiagnosticMargin(TextSegmentCollection<DiagnosticMarker> markers) : AbstractMargin
{
    private static readonly Brush ErrorBrush = CodeEditor.Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35)));
    private static readonly Brush WarningBrush = CodeEditor.Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0x9B, 0x16)));

    protected override Size MeasureOverride(Size availableSize) => new(10, 0);

    protected override void OnRender(DrawingContext dc)
    {
        var view = TextView;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (view == null || !view.VisualLinesValid) return;
        foreach (var line in view.VisualLines)
        {
            var doc = line.FirstDocumentLine;
            var found = markers.FindOverlappingSegments(doc.Offset, Math.Max(1, line.LastDocumentLine.EndOffset - doc.Offset)).ToList();
            if (found.Count == 0) continue;
            var brush = found.Any(m => m.Severity == DtsSeverity.Error) ? ErrorBrush : WarningBrush;
            double y = line.VisualTop - view.VerticalOffset + line.Height / 2;
            dc.DrawEllipse(brush, null, new Point(5, y), 3.5, 3.5);
        }
    }

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView != null) oldTextView.VisualLinesChanged -= Redraw;
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView != null) newTextView.VisualLinesChanged += Redraw;
    }

    private void Redraw(object? sender, EventArgs e) => InvalidateVisual();
}

/// <summary>Keeps the indentation of the line above; one tab more after "{", one less for a line with "}".</summary>
internal sealed class DtsIndentationStrategy : IIndentationStrategy
{
    public void IndentLine(TextDocument document, DocumentLine line)
    {
        var prev = line.PreviousLine;
        if (prev == null) return;
        var prevText = document.GetText(prev);
        var indent = prevText[..(prevText.Length - prevText.TrimStart().Length)];
        var code = prevText;
        int cmt = code.IndexOf("//", StringComparison.Ordinal);
        if (cmt >= 0) code = code[..cmt];
        if (code.TrimEnd().EndsWith('{')) indent += "\t";
        var curText = document.GetText(line);
        int curIndent = curText.Length - curText.TrimStart().Length;
        if (curText.TrimStart().StartsWith('}') && indent.Length > 0) indent = indent[..^1];
        document.Replace(line.Offset, curIndent, indent);
    }

    public void IndentLines(TextDocument document, int beginLine, int endLine)
    {
    }
}

// ====================================================================== completion items

internal sealed class DtsCompletionData(DtsCompletionItem item, CodeEditor owner) : ICompletionData
{
    private object? _content;

    public ImageSource? Image => null;

    public string Text => item.Text;

    public object Content => _content ??= BuildContent();

    public object? Description => item.Detail;

    public double Priority => item.Priority;

    private object BuildContent()
    {
        var (glyph, color) = item.Kind switch
        {
            DtsCompletionKind.Label => ("&", "#4FC1FF"),
            DtsCompletionKind.Property => ("P", "#9CDCFE"),
            DtsCompletionKind.Node => ("N", "#DCDCAA"),
            DtsCompletionKind.Value => ("V", "#CE9178"),
            DtsCompletionKind.Keyword => ("K", "#C586C0"),
            DtsCompletionKind.Directive => ("#", "#569CD6"),
            DtsCompletionKind.Macro => ("M", "#4EC9B0"),
            DtsCompletionKind.Folder => ("/", "#D7BA7D"),
            DtsCompletionKind.File => ("F", "#D7BA7D"),
            _ => ("·", "#A0A0A0"),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var badge = new TextBlock
        {
            Text = glyph,
            Width = 16,
            FontWeight = FontWeights.Bold,
            TextAlignment = TextAlignment.Center,
            Foreground = CodeEditor.Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))),
            Margin = new Thickness(0, 0, 6, 0),
        };
        var name = new TextBlock { Text = item.Text };
        name.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        panel.Children.Add(badge);
        panel.Children.Add(name);
        if (!string.IsNullOrEmpty(item.Detail) && item.Kind is DtsCompletionKind.Label or DtsCompletionKind.Macro)
        {
            var detail = new TextBlock { Text = "  " + Shorten(item.Detail!, 48), Opacity = 0.6 };
            panel.Children.Add(detail);
        }
        return panel;
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        textArea.Document.Replace(completionSegment, item.InsertText);
        // a folder of an include path: offer its contents right away
        if (item.Kind == DtsCompletionKind.Folder)
            textArea.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => owner.ShowCompletion());
    }
}
