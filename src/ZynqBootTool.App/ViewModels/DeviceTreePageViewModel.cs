using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Payload;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;

namespace ZynqBootTool.App.ViewModels;

/// <summary>One compiler message; <see cref="Line"/> and <see cref="Column"/> are 1-based (0 = unknown).</summary>
public sealed record DiagnosticRow(int Line, int Column, DtsSeverity Severity, string Message, string Text)
{
    public bool IsError => Severity == DtsSeverity.Error;

    public bool IsWarning => Severity == DtsSeverity.Warning;

    public static DiagnosticRow From(DtsDiagnostic d) =>
        new(d.Line, d.Column, d.Severity, d.Code is null ? d.Message : $"{d.Message} [{d.Code}]", d.ToString());
}

/// <summary>Device trees of the open image: DTS text editing, bootargs, import and export (DTS code from ItbEditor).</summary>
public sealed partial class DeviceTreePageViewModel : LocalizedViewModel
{
    private readonly ImageSession _session;
    private readonly DialogService _dialogs;
    private byte[]? _loadedDtb;
    private bool _writing;

    public DeviceTreePageViewModel(ImageSession session, DialogService dialogs)
    {
        _session = session;
        _dialogs = dialogs;
        _session.ImageChanged += (_, _) =>
        {
            if (!_writing)
            {
                RefreshTrees();
            }
        };
        RefreshTrees();
    }

    public ObservableCollection<DeviceTreeLocation> Trees { get; } = new();

    public ObservableCollection<DiagnosticRow> Diagnostics { get; } = new();

    public bool HasImage => _session.Image is not null;

    public bool HasTrees => Trees.Count > 0;

    public bool HasNoTrees => HasImage && Trees.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTree))]
    [NotifyCanExecuteChangedFor(nameof(ApplyDtsCommand), nameof(ApplyBootargsCommand), nameof(RevertCommand), nameof(ExportDtsCommand), nameof(ExportDtbCommand), nameof(ImportCommand))]
    private DeviceTreeLocation? _selectedTree;

    public bool HasTree => SelectedTree is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModified))]
    private string _dtsText = "";

    private string _loadedText = "";

    public bool IsModified => HasTree && DtsText != _loadedText;

    [ObservableProperty]
    private string _bootargs = "";

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private InfoBarSeverity _statusSeverity;

    [ObservableProperty]
    private bool _isStatusOpen;

    /// <summary>"✔ no problems" or the number of errors and warnings of the last check.</summary>
    [ObservableProperty]
    private string _checkSummary = "";

    /// <summary>Raised to put the caret on a diagnostic in the DTS text.</summary>
    public event EventHandler<DiagnosticRow>? GoToLineRequested;

    partial void OnSelectedTreeChanged(DeviceTreeLocation? value) => LoadSelected();

    public void GoToLine(DiagnosticRow? row)
    {
        if (row is { Line: > 0 })
        {
            GoToLineRequested?.Invoke(this, row);
        }
    }

    private void RefreshTrees()
    {
        string? previous = SelectedTree?.DisplayName;
        Trees.Clear();
        if (_session.Image is { } image)
        {
            foreach (var t in DeviceTrees.Find(image))
            {
                Trees.Add(t);
            }
        }

        SelectedTree = Trees.FirstOrDefault(t => t.DisplayName == previous) ?? Trees.FirstOrDefault();
        if (SelectedTree is null)
        {
            LoadSelected();
        }

        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(HasTrees));
        OnPropertyChanged(nameof(HasNoTrees));
    }

    /// <summary>
    /// Compiles the text in the background (live check after a pause in typing). Returns null when the text changed
    /// meanwhile; the result is also shown in <see cref="Diagnostics"/>.
    /// </summary>
    public async Task<IReadOnlyList<DiagnosticRow>?> CheckAsync()
    {
        string text = DtsText;
        var original = _loadedDtb;
        if (!HasTree || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        IReadOnlyList<DtsDiagnostic> diagnostics;
        try
        {
            diagnostics = (await Task.Run(() => DeviceTrees.Compile(text, original))).Diagnostics;
        }
        catch (Exception ex) when (ex is FdtException or InvalidOperationException or ArgumentException)
        {
            return null;
        }

        return text == DtsText ? ShowDiagnostics(diagnostics) : null;
    }

    private List<DiagnosticRow> ShowDiagnostics(IReadOnlyList<DtsDiagnostic> diagnostics)
    {
        var rows = diagnostics.Where(d => d.Severity != DtsSeverity.Info && d.File is null).Select(DiagnosticRow.From).ToList();
        Diagnostics.Clear();
        foreach (var r in rows)
        {
            Diagnostics.Add(r);
        }

        int errors = rows.Count(r => r.IsError);
        int warnings = rows.Count(r => r.IsWarning);
        CheckSummary = errors + warnings == 0
            ? "✔ " + Loc.Get("Dt_CheckOk")
            : string.Create(CultureInfo.CurrentCulture, $"✖ {errors}   ⚠ {warnings}");
        return rows;
    }

    private void LoadSelected()
    {
        Diagnostics.Clear();
        CheckSummary = "";
        if (SelectedTree is not { } tree)
        {
            _loadedDtb = null;
            _loadedText = "";
            DtsText = "";
            Bootargs = "";
            Summary = "";
            return;
        }

        try
        {
            _loadedDtb = DeviceTrees.Read(tree);
            _loadedText = DeviceTrees.Decompile(_loadedDtb);
            DtsText = _loadedText;
            Bootargs = DeviceTrees.GetBootargs(_loadedDtb) ?? "";
            var root = FdtBlob.Read(_loadedDtb).Root;
            Summary = Loc.Format("Dt_Summary", root.GetString("model") ?? "—", Formatting.Size(_loadedDtb.Length),
                root.DescendantsAndSelf().Count().ToString(CultureInfo.CurrentCulture));
        }
        catch (Exception ex) when (ex is FdtException or BootImageException or NotSupportedException or InvalidDataException)
        {
            _loadedDtb = null;
            _loadedText = "";
            DtsText = "";
            Summary = "";
            Show(ex.Message, InfoBarSeverity.Error);
        }

        OnPropertyChanged(nameof(IsModified));
    }

    [RelayCommand(CanExecute = nameof(HasTree))]
    private void ApplyDts()
    {
        if (SelectedTree is not { } tree)
        {
            return;
        }

        var result = DeviceTrees.Compile(DtsText, _loadedDtb);
        ShowDiagnostics(result.Diagnostics);

        if (result.Dtb is null)
        {
            Show(Loc.Get("Dt_CompileFailed"), InfoBarSeverity.Error);
            if (Diagnostics.FirstOrDefault(d => d.IsError) is { } first)
            {
                GoToLine(first);
            }

            return;
        }

        Write(tree, result.Dtb);
    }

    [RelayCommand(CanExecute = nameof(HasTree))]
    private void ApplyBootargs()
    {
        if (SelectedTree is not { } tree || _loadedDtb is null)
        {
            return;
        }

        try
        {
            Write(tree, DeviceTrees.SetBootargs(_loadedDtb, Bootargs.Length == 0 ? null : Bootargs));
        }
        catch (FdtException ex)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(HasTree))]
    private void Revert() => LoadSelected();

    [RelayCommand(CanExecute = nameof(HasTree))]
    private void ExportDts()
    {
        if (SelectedTree is not { } tree || _dialogs.SaveFile("DTS (*.dts)|*.dts", BaseName(tree) + ".dts") is not { } target)
        {
            return;
        }

        Run(() => File.WriteAllText(target.Path, DtsText, new UTF8Encoding(false)));
    }

    [RelayCommand(CanExecute = nameof(HasTree))]
    private void ExportDtb()
    {
        if (SelectedTree is not { } tree || _loadedDtb is null || _dialogs.SaveFile("DTB (*.dtb)|*.dtb", BaseName(tree) + ".dtb") is not { } target)
        {
            return;
        }

        Run(() => File.WriteAllBytes(target.Path, _loadedDtb));
    }

    /// <summary>Loads a .dts into the editor (to review, then apply) or writes a .dtb straight into the image.</summary>
    [RelayCommand(CanExecute = nameof(HasTree))]
    private void Import()
    {
        if (SelectedTree is not { } tree || _dialogs.OpenFile("Device tree (*.dts;*.dtb)|*.dts;*.dtb|All files (*.*)|*.*") is not { } path)
        {
            return;
        }

        Run(() =>
        {
            var bytes = File.ReadAllBytes(path);
            if (FdtBlob.HasMagic(bytes))
            {
                Write(tree, bytes);
            }
            else
            {
                DtsText = Encoding.UTF8.GetString(bytes);
                Show(Loc.Get("Dt_Imported"), InfoBarSeverity.Informational);
            }
        });
    }

    private void Write(DeviceTreeLocation tree, byte[] dtb)
    {
        try
        {
            _writing = true;
            var remarks = DeviceTrees.Write(tree, dtb);
            _session.MarkChanged();
            string name = tree.DisplayName;
            Trees.Clear();
            foreach (var t in DeviceTrees.Find(_session.Image!))
            {
                Trees.Add(t);
            }

            SelectedTree = Trees.FirstOrDefault(t => t.DisplayName == name) ?? Trees.FirstOrDefault();
            LoadSelected(); // the location may compare equal to the old one: reload the written tree explicitly
            string text = Loc.Format("Dt_Applied", name);
            if (remarks.Count > 0)
            {
                text += "\n" + string.Join("\n", remarks);
            }

            Show(text, remarks.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or FdtException or NotSupportedException)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _writing = false;
        }
    }

    private static string BaseName(DeviceTreeLocation tree) =>
        PartitionContent.Sanitize(Path.GetFileNameWithoutExtension(tree.FitImage ?? tree.Partition.ImageName));

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void Show(string text, InfoBarSeverity severity)
    {
        StatusText = text;
        StatusSeverity = severity;
        IsStatusOpen = true;
    }
}
