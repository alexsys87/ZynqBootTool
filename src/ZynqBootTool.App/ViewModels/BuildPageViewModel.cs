using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.App.Views.Pages;
using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.App.ViewModels;

/// <summary>Builds a boot image from a BIF, like <c>bootgen -image boot.bif -o BOOT.BIN</c>.</summary>
public sealed partial class BuildPageViewModel : LocalizedViewModel
{
    private const string BifFilter = "BIF (*.bif)|*.bif|All files (*.*)|*.*";

    private readonly DialogService _dialogs;
    private readonly ImageSession _session;

    public BuildPageViewModel(DialogService dialogs, ImageSession session)
    {
        _dialogs = dialogs;
        _session = session;
        Architectures = new[]
        {
            new LocalizedOption<BootArch>(BootArch.Zynq, "Arch_Zynq"),
            new LocalizedOption<BootArch>(BootArch.ZynqMP, "Arch_ZynqMP"),
        };
        SelectedArch = Architectures[0];
    }

    public IReadOnlyList<LocalizedOption<BootArch>> Architectures { get; }

    [ObservableProperty]
    private LocalizedOption<BootArch> _selectedArch = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BifFileText))]
    private string? _bifPath;

    [ObservableProperty]
    private string _bifText = Example(BootArch.Zynq);

    [ObservableProperty]
    private string _outputPath = "";

    [ObservableProperty]
    private string _log = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenResultCommand))]
    private string? _lastOutput;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private InfoBarSeverity _statusSeverity;

    [ObservableProperty]
    private bool _isStatusOpen;

    public string BifFileText => BifPath ?? Loc.Get("Build_Unsaved");

    partial void OnSelectedArchChanged(LocalizedOption<BootArch> value)
    {
        if (BifPath is null && (BifText == Example(BootArch.Zynq) || BifText == Example(BootArch.ZynqMP)))
        {
            BifText = Example(value.Value);
        }
    }

    [RelayCommand]
    private void OpenBif()
    {
        if (_dialogs.OpenFile(BifFilter) is not { } path)
        {
            return;
        }

        try
        {
            BifText = File.ReadAllText(path);
            BifPath = path;
            if (string.IsNullOrEmpty(OutputPath))
            {
                OutputPath = Path.Combine(Path.GetDirectoryName(path) ?? "", "BOOT.BIN");
            }

            // A guess only: ZynqMP-only attributes in the text select ZynqMP.
            if (BifText.Contains("pmufw_image", StringComparison.OrdinalIgnoreCase) || BifText.Contains("destination_cpu", StringComparison.OrdinalIgnoreCase)
                || BifText.Contains("exception_level", StringComparison.OrdinalIgnoreCase))
            {
                SelectedArch = Architectures[1];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void SaveBif()
    {
        string? path = BifPath;
        if (path is null)
        {
            if (_dialogs.SaveFile(BifFilter, "boot.bif") is not { } target)
            {
                return;
            }

            path = target.Path;
        }

        try
        {
            File.WriteAllText(path, BifText, new UTF8Encoding(false));
            BifPath = path;
            Show(Loc.Format("Build_BifSaved", path), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        if (_dialogs.SaveFile("Boot image (*.bin)|*.bin|All files (*.*)|*.*", string.IsNullOrEmpty(OutputPath) ? "BOOT.BIN" : Path.GetFileName(OutputPath)) is { } target)
        {
            OutputPath = target.Path;
        }
    }

    [RelayCommand]
    private void Build()
    {
        var log = new StringBuilder();
        try
        {
            if (string.IsNullOrWhiteSpace(OutputPath))
            {
                throw new BootImageException(Loc.Get("Build_NoOutput"));
            }

            string baseDir = BifPath is not null ? Path.GetDirectoryName(Path.GetFullPath(BifPath))! : Path.GetDirectoryName(Path.GetFullPath(OutputPath))!;
            var doc = BifDocument.Parse(BifText);
            var messages = new List<string>();
            var image = BifBuilder.Build(doc, SelectedArch.Value, f => BifBuilder.ReadRelative(baseDir, f), new FolderKeyFiles(baseDir), messages);
            var result = BootImageWriter.Write(image);
            File.WriteAllBytes(OutputPath, result.Bytes);

            foreach (var m in messages)
            {
                log.AppendLine(m);
            }

            log.AppendLine();
            foreach (var r in result.Layout)
            {
                log.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "0x{0:X8}  {1,10}  {2}", r.Offset, r.Length, r.Name));
            }

            foreach (var w in result.Warnings)
            {
                log.AppendLine("! " + w);
            }

            LastOutput = OutputPath;
            Show(Loc.Format("Build_Done", OutputPath, Formatting.Size(result.Bytes.Length)), result.Warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.AppendLine(ex.Message);
            Show(ex.Message, InfoBarSeverity.Error);
        }

        Log = log.ToString();
    }

    private bool CanOpenResult() => LastOutput is not null;

    [RelayCommand(CanExecute = nameof(CanOpenResult))]
    private void OpenResult()
    {
        if (LastOutput is null)
        {
            return;
        }

        try
        {
            _session.Open(LastOutput, SelectedArch.Value);
            _session.RequestNavigation(typeof(ImagePage));
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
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

    private static string Example(BootArch arch) => arch == BootArch.Zynq
        ? "the_ROM_image:\n{\n  [bootloader] fsbl.elf\n  system.bit\n  u-boot.elf\n  [load=0x00100000] system.dtb\n}\n"
        : "the_ROM_image:\n{\n  [pmufw_image] pmufw.elf\n  [bootloader, destination_cpu=a53-0] fsbl.elf\n  [destination_device=pl] system.bit\n  [destination_cpu=a53-0, exception_level=el-3, trustzone] bl31.elf\n  [destination_cpu=a53-0, exception_level=el-2] u-boot.elf\n  [load=0x00100000, destination_cpu=a53-0] system.dtb\n}\n";
}
