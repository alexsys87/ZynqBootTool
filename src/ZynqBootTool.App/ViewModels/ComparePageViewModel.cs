using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Compare;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;

namespace ZynqBootTool.App.ViewModels;

/// <summary>One value of the selected row on both sides.</summary>
public sealed record FieldRow(string Name, string Left, string Right, bool IsChanged);

/// <summary>A row of the comparison list: the boot header or a pair of partitions.</summary>
public sealed class CompareRow : LocalizedViewModel
{
    public CompareRow(PartitionComparison? pair, IReadOnlyList<FieldDiff> fields, DiffStatus status)
    {
        Pair = pair;
        Fields = fields;
        Status = status;
    }

    /// <summary>Null for the boot header row.</summary>
    public PartitionComparison? Pair { get; }

    public IReadOnlyList<FieldDiff> Fields { get; }

    public DiffStatus Status { get; }

    public bool IsHeader => Pair is null;

    public string Number => Pair is null
        ? ""
        : string.Create(CultureInfo.InvariantCulture, $"{Index(Pair.LeftIndex)} / {Index(Pair.RightIndex)}");

    public string Name => Pair?.Name ?? Loc.Get("Cmp_BootHeader");

    public string StatusText => Loc.Get(Status switch
    {
        DiffStatus.Same => "Cmp_Status_Same",
        DiffStatus.Moved => "Cmp_Status_Moved",
        DiffStatus.Changed => "Cmp_Status_Changed",
        DiffStatus.Added => "Cmp_Status_Added",
        _ => "Cmp_Status_Removed",
    });

    public string LeftSize => Pair?.Left is { } l ? Size(l.Data.Length) : "";

    public string RightSize => Pair?.Right is { } r ? Size(r.Data.Length) : "";

    public bool IsChanged => Status is DiffStatus.Changed;

    public bool IsAdded => Status is DiffStatus.Added;

    public bool IsRemoved => Status is DiffStatus.Removed;

    public bool IsMoved => Status is DiffStatus.Moved;

    private static string Index(int? i) => i is { } v ? v.ToString(CultureInfo.InvariantCulture) : "–";

    private static string Size(long bytes) => bytes.ToString("N0", CultureInfo.CurrentCulture);
}

/// <summary>
/// Compare page: two boot images (files or the open image) side by side — header fields, partitions paired by name,
/// the fields of the selected pair and its differences as DTS lines or a hex dump.
/// </summary>
public sealed partial class ComparePageViewModel : LocalizedViewModel
{
    private const string ImageFilter = "Boot image (*.bin)|*.bin|All files (*.*)|*.*";
    private const int HexRows = 2000;

    private readonly ImageSession _session;
    private readonly DialogService _dialogs;
    private ReadResult? _left;
    private ReadResult? _right;
    private ImageComparison? _comparison;
    private int _detailsVersion;

    public ComparePageViewModel(ImageSession session, DialogService dialogs)
    {
        _session = session;
        _dialogs = dialogs;
        _session.ImageChanged += (_, _) => OnPropertyChanged(nameof(HasOpenImage));
        _summary = Loc.Get("Cmp_Hint");
    }

    public ObservableCollection<CompareRow> Rows { get; } = new();

    public ObservableCollection<FieldRow> Fields { get; } = new();

    public bool HasOpenImage => _session.Image is not null;

    /// <summary>File name (or "open image") of each side; empty until chosen.</summary>
    [ObservableProperty]
    private string _leftName = "";

    [ObservableProperty]
    private string _rightName = "";

    [ObservableProperty]
    private string? _leftPath;

    [ObservableProperty]
    private string? _rightPath;

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComparison))]
    private bool _isCompared;

    public bool HasComparison => IsCompared;

    [ObservableProperty]
    private CompareRow? _selectedRow;

    [ObservableProperty]
    private bool _onlyChangedFields = true;

    /// <summary>Show bytes even when the pair has a text form (DTS, FIT description).</summary>
    [ObservableProperty]
    private bool _hexMode;

    [ObservableProperty]
    private bool _hasTextForm;

    [ObservableProperty]
    private string _diffText = "";

    [ObservableProperty]
    private string _diffSummary = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private InfoBarSeverity _statusSeverity;

    [ObservableProperty]
    private bool _isStatusOpen;

    partial void OnSelectedRowChanged(CompareRow? value) => _ = ShowDetailsAsync();

    partial void OnOnlyChangedFieldsChanged(bool value) => FillFields();

    partial void OnHexModeChanged(bool value) => _ = ShowDetailsAsync();

    protected override void OnCultureChanged()
    {
        base.OnCultureChanged();
        if (_comparison is not null)
        {
            Summary = SummaryOf(_comparison);
        }

        _ = ShowDetailsAsync();
    }

    [RelayCommand]
    private void PickLeft()
    {
        if (_dialogs.OpenFile(ImageFilter, Loc.Get("Cmp_PickLeft"), Folder(LeftPath ?? RightPath)) is { } path)
        {
            LoadFile(path, left: true);
        }
    }

    [RelayCommand]
    private void PickRight()
    {
        if (_dialogs.OpenFile(ImageFilter, Loc.Get("Cmp_PickRight"), Folder(RightPath ?? LeftPath)) is { } path)
        {
            LoadFile(path, left: false);
        }
    }

    /// <summary>The image open in the editor, with unsaved changes, as the left side.</summary>
    [RelayCommand]
    private void UseOpenImage()
    {
        if (_session.Image is not { } image)
        {
            return;
        }

        try
        {
            _left = !_session.IsDirty && _session.LastRead is { } read
                ? read
                : BootImageReader.Read(BootImageWriter.Write(image).Bytes);
            LeftPath = null;
            LeftName = _session.IsDirty ? Loc.Format("Cmp_OpenImageUnsaved", _session.DisplayName) : Loc.Format("Cmp_OpenImage", _session.DisplayName);
            Run();
        }
        catch (BootImageException ex)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void Swap()
    {
        (_left, _right) = (_right, _left);
        (LeftName, RightName) = (RightName, LeftName);
        (LeftPath, RightPath) = (RightPath, LeftPath);
        Run();
    }

    /// <summary>Reads both files again (after they were rebuilt elsewhere).</summary>
    [RelayCommand]
    private void Reload()
    {
        if (LeftPath is { } l)
        {
            LoadFile(l, left: true, compare: false);
        }

        if (RightPath is { } r)
        {
            LoadFile(r, left: false, compare: false);
        }

        Run();
    }

    /// <summary>Files dropped on the page: two fill both sides, one fills the empty (or right) side.</summary>
    public void Drop(IReadOnlyList<string> files)
    {
        if (files.Count >= 2)
        {
            LoadFile(files[0], left: true, compare: false);
            LoadFile(files[1], left: false);
        }
        else if (files.Count == 1)
        {
            LoadFile(files[0], left: _left is null);
        }
    }

    /// <summary>Opens the two files and compares them (smoke test, command line).</summary>
    public void CompareFiles(string left, string right)
    {
        LoadFile(left, left: true, compare: false);
        LoadFile(right, left: false);
    }

    private void LoadFile(string path, bool left, bool compare = true)
    {
        try
        {
            var result = BootImageReader.Read(File.ReadAllBytes(path));
            if (left)
            {
                _left = result;
                LeftPath = path;
                LeftName = Path.GetFileName(path);
            }
            else
            {
                _right = result;
                RightPath = path;
                RightName = Path.GetFileName(path);
            }

            if (compare)
            {
                Run();
            }
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            Show(Loc.Format("Cmp_ReadFailed", Path.GetFileName(path), ex.Message), InfoBarSeverity.Error);
        }
    }

    private void Run()
    {
        IsStatusOpen = false;
        Rows.Clear();
        Fields.Clear();
        DiffText = "";
        DiffSummary = "";
        if (_left is null || _right is null)
        {
            _comparison = null;
            IsCompared = false;
            Summary = Loc.Get(_left is null && _right is null ? "Cmp_Hint" : "Cmp_PickOther");
            return;
        }

        var c = BootImageComparer.Compare(_left, _right);
        _comparison = c;
        Rows.Add(new CompareRow(null, c.Header, c.HeaderChanged ? DiffStatus.Changed : DiffStatus.Same));
        foreach (var p in c.Partitions)
        {
            Rows.Add(new CompareRow(p, p.Fields, p.Status));
        }

        IsCompared = true;
        Summary = SummaryOf(c);
        SelectedRow = Rows.FirstOrDefault(r => r.Status is not (DiffStatus.Same or DiffStatus.Moved)) ?? Rows[0];
    }

    private static string SummaryOf(ImageComparison c)
    {
        if (c.IsEquivalent)
        {
            return Loc.Get(c.Partitions.Any(p => p.Status == DiffStatus.Moved) ? "Cmp_SummaryMoved" : "Cmp_SummarySame");
        }

        string text = Loc.Format("Cmp_SummaryDiff", c.ChangedPartitions, c.Partitions.Count);
        return c.HeaderChanged ? text + " " + Loc.Get("Cmp_SummaryHeader") : text;
    }

    private void FillFields()
    {
        Fields.Clear();
        if (SelectedRow is not { } row)
        {
            return;
        }

        foreach (var f in row.Fields.Where(f => !OnlyChangedFields || f.IsChanged))
        {
            Fields.Add(new FieldRow(f.Name, f.Left ?? "—", f.Right ?? "—", f.IsChanged));
        }
    }

    private async Task ShowDetailsAsync()
    {
        int version = ++_detailsVersion;
        FillFields();
        DiffText = "";
        DiffSummary = "";
        HasTextForm = false;
        if (SelectedRow?.Pair is not { } pair || _left is null || _right is null)
        {
            return;
        }

        if (pair.Left is not { } l || pair.Right is not { } r)
        {
            DiffSummary = Loc.Get(pair.Left is null ? "Cmp_OnlyRight" : "Cmp_OnlyLeft");
            return;
        }

        if (!pair.DataDiffers)
        {
            DiffSummary = Loc.Get("Cmp_DataSame");
            return;
        }

        var leftArch = _left.Image.Arch;
        var rightArch = _right.Image.Arch;
        bool hex = HexMode;
        string leftName = LeftName, rightName = RightName;
        IsBusy = true;
        try
        {
            var (count, ranges, text, hasText) = await Task.Run(() =>
            {
                long n = ByteDiff.Count(l.Data, r.Data);
                int runs = ByteDiff.Ranges(l.Data, r.Data, mergeGap: 16).Count;
                string? lt = BootImageComparer.ContentText(leftArch, l);
                string? rt = lt is null ? null : BootImageComparer.ContentText(rightArch, r);
                bool textForm = lt is not null && rt is not null;
                string body = textForm && !hex ? TextDiff.Unified(lt!, rt!, 3, leftName, rightName) : "";
                if (body.Length == 0)
                {
                    body = ByteDiff.HexDump(l.Data, r.Data, HexRows);
                }

                return (n, runs, body, textForm);
            });
            if (version != _detailsVersion)
            {
                return;
            }

            HasTextForm = hasText;
            DiffText = text;
            DiffSummary = Loc.Format("Cmp_BytesDiffer", count, ranges);
        }
        finally
        {
            if (version == _detailsVersion)
            {
                IsBusy = false;
            }
        }
    }

    private static string? Folder(string? path) => path is null ? null : Path.GetDirectoryName(path);

    private void Show(string text, InfoBarSeverity severity)
    {
        StatusText = text;
        StatusSeverity = severity;
        IsStatusOpen = true;
    }
}
