using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ItbEditor.Controls;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

/// <summary>
/// Device tree page. The DTS editor is ItbEditor's <see cref="CodeEditor"/> (AvalonEdit with DTS
/// highlighting, completion, folding and go to definition). It is configured from code, so the
/// text is kept in step with the view model here, and a live check compiles the source shortly
/// after each edit and underlines the errors in the editor.
/// </summary>
public partial class DeviceTreePage : Page
{
    private const double MinFontSize = 8;
    private const double MaxFontSize = 28;

    private readonly DeviceTreePageViewModel _viewModel;
    private readonly DispatcherTimer _checkTimer;
    private bool _syncing;

    public DeviceTreePage(DeviceTreePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        _checkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _checkTimer.Tick += OnCheckTimer;

        Code.Text = viewModel.DtsText;
        Code.ClearHistory();
        Code.TextChanged += OnEditorTextChanged;
        Code.CaretMoved += (_, _) => UpdateCaret();
        Code.ZoomRequested += (_, delta) => ChangeFont(delta);

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Diagnostics.CollectionChanged += OnDiagnosticsChanged;
        viewModel.GoToLineRequested += (_, row) => Code.GoToLine(row.Line, Math.Max(1, row.Column));
        PreviewKeyDown += OnPagePreviewKeyDown;
        UpdateCaret();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DeviceTreePageViewModel.DtsText) || _syncing)
        {
            return;
        }

        // A new tree was selected, or the text was reverted or imported: replace the editor content.
        _syncing = true;
        try
        {
            Code.Text = _viewModel.DtsText;
            Code.ClearHistory();
        }
        finally
        {
            _syncing = false;
        }

        _checkTimer.Stop();
        if (_viewModel.Diagnostics.Count == 0)
        {
            Code.SetDiagnostics([]);
        }

        UpdateCaret();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        _syncing = true;
        try
        {
            _viewModel.DtsText = Code.Text;
        }
        finally
        {
            _syncing = false;
        }

        _checkTimer.Stop();
        _checkTimer.Start();
    }

    private async void OnCheckTimer(object? sender, EventArgs e)
    {
        _checkTimer.Stop();
        if (!_viewModel.HasTree)
        {
            return;
        }

        var rows = await _viewModel.CheckAsync();
        if (rows is not null)
        {
            ShowInEditor(rows);
        }
    }

    /// <summary>Mirrors the list under the editor (filled by the live check or by Apply) as squiggles.</summary>
    private void OnDiagnosticsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ShowInEditor(_viewModel.Diagnostics);

    private void ShowInEditor(IEnumerable<DiagnosticRow> rows) =>
        Code.SetDiagnostics(rows.Select(r => new EditorDiagnostic(r.Line, r.Column, r.Severity, r.Message)).ToList());

    private void UpdateCaret()
    {
        var (line, column) = Code.CaretPosition;
        CaretText.Text = Loc.Format("Dt_Caret", line, column, Code.LineCount);
    }

    private void ChangeFont(double delta) =>
        Code.EditorFontSize = Math.Clamp(Code.EditorFontSize + delta, MinFontSize, MaxFontSize);

    private void OnDiagnosticDoubleClick(object sender, MouseButtonEventArgs e) =>
        _viewModel.GoToLine(DiagnosticsList.SelectedItem as DiagnosticRow);

    private void OnDiagnosticKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.GoToLine(DiagnosticsList.SelectedItem as DiagnosticRow);
            e.Handled = true;
        }
    }

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control && (e.Key == Key.F || e.Key == Key.H) && _viewModel.HasTree)
        {
            ShowFind();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 && FindBox.Text.Length > 0)
        {
            DoFind(mods == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && FindBar.Visibility == Visibility.Visible)
        {
            CloseFind();
            e.Handled = true;
        }
    }

    // ---- find and replace ----

    private void OnShowFind(object sender, RoutedEventArgs e) => ShowFind();

    private void ShowFind()
    {
        FindBar.Visibility = Visibility.Visible;
        string selected = Code.SelectedText;
        if (selected.Length > 0 && !selected.Contains('\n', StringComparison.Ordinal))
        {
            FindBox.Text = selected;
        }

        FindResult.Text = "";
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        Code.FocusEditor();
    }

    private void OnCloseFind(object sender, RoutedEventArgs e) => CloseFind();

    private bool MatchCaseOn => MatchCase.IsChecked == true;

    private void DoFind(bool backwards)
    {
        if (FindBox.Text.Length == 0)
        {
            return;
        }

        FindResult.Text = Code.Find(FindBox.Text, MatchCaseOn, backwards)
            ? ""
            : Loc.Format("Dt_NotFound", FindBox.Text);
    }

    private void OnFindNext(object sender, RoutedEventArgs e) => DoFind(false);

    private void OnFindPrevious(object sender, RoutedEventArgs e) => DoFind(true);

    private void OnFindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DoFind(Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
    }

    private void OnReplaceKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnReplace(sender, e);
            e.Handled = true;
        }
    }

    private void OnReplace(object sender, RoutedEventArgs e)
    {
        if (FindBox.Text.Length == 0)
        {
            return;
        }

        FindResult.Text = Code.ReplaceNext(FindBox.Text, ReplaceBox.Text, MatchCaseOn)
            ? ""
            : Loc.Format("Dt_NotFound", FindBox.Text);
    }

    private void OnReplaceAll(object sender, RoutedEventArgs e)
    {
        if (FindBox.Text.Length == 0)
        {
            return;
        }

        int count = Code.ReplaceAll(FindBox.Text, ReplaceBox.Text, MatchCaseOn);
        FindResult.Text = Loc.Format("Dt_Replaced", count);
    }
}
