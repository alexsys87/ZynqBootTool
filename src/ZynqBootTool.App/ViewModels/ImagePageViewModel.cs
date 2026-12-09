using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InfoBarSeverity = Wpf.Ui.Controls.InfoBarSeverity;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.Core.Bif;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Secure;
using ZynqBootTool.Core.Payload;
using PA = ZynqBootTool.Core.Boot.PartitionAttributes;

namespace ZynqBootTool.App.ViewModels;

/// <summary>A row of the checks list.</summary>
public sealed record IssueRow(CheckSeverity Severity, string Text, BootPartition? Partition)
{
    public bool IsError => Severity == CheckSeverity.Error;

    public bool IsWarning => Severity == CheckSeverity.Warning;

    public string Mark => Severity switch
    {
        CheckSeverity.Error => "✖",
        CheckSeverity.Warning => "⚠",
        _ => "ℹ",
    };
}

/// <summary>Editor of the open boot image: partition table, partition properties, boot header.</summary>
public sealed partial class ImagePageViewModel : LocalizedViewModel
{
    private const string ImageFilter = "Boot image (*.bin)|*.bin|All files (*.*)|*.*";
    private const string AnyFilter = "All files (*.*)|*.*|ELF (*.elf)|*.elf|Bitstream (*.bit;*.bin)|*.bit;*.bin";

    private readonly ImageSession _session;
    private readonly DialogService _dialogs;
    private bool _loading;

    public ImagePageViewModel(ImageSession session, DialogService dialogs)
    {
        _session = session;
        _dialogs = dialogs;
        Security = new SecurityViewModel(session, dialogs, (text, ok) => ShowStatus(text, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error));
        _session.ImageChanged += (_, _) => Refresh();
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ImageSession.IsDirty) or nameof(ImageSession.FilePath))
            {
                OnPropertyChanged(nameof(Title));
                SaveCommand.NotifyCanExecuteChanged();
            }
        };

        Devices = new[]
        {
            new LocalizedOption<DestinationDevice>(DestinationDevice.None, "Device_None"),
            new LocalizedOption<DestinationDevice>(DestinationDevice.PS, "Device_PS"),
            new LocalizedOption<DestinationDevice>(DestinationDevice.PL, "Device_PL"),
            new LocalizedOption<DestinationDevice>(DestinationDevice.Internal, "Device_Internal"),
        };
        Cpus = Enum.GetValues<DestinationCpu>().Select(c => new LocalizedOption<DestinationCpu>(c, "Cpu_" + c)).ToArray();
        Owners = new[]
        {
            new LocalizedOption<PartitionOwner>(PartitionOwner.Fsbl, "Owner_Fsbl"),
            new LocalizedOption<PartitionOwner>(PartitionOwner.UBoot, "Owner_UBoot"),
        };
        BootDevices = Enumerable.Range(0, 12).Select(i => new LocalizedOption<uint>((uint)i, "BootDevice_" + i.ToString(CultureInfo.InvariantCulture))).ToArray();
        Refresh();
    }

    public ObservableCollection<PartitionRowViewModel> Rows { get; } = new();

    /// <summary>Image checks and remarks from reading the file.</summary>
    public ObservableCollection<IssueRow> Issues { get; } = new();

    public string IssuesSummary => Issues.Count == 0
        ? Loc.Get("Check_None")
        : Loc.Format("Check_Summary", Issues.Count(i => i.Severity == CheckSeverity.Error), Issues.Count(i => i.Severity == CheckSeverity.Warning));

    /// <summary>What the selected partition holds (DTB, FIT, uImage, bitstream).</summary>
    public string ContentTitle { get; private set; } = "";

    public string ContentDetails { get; private set; } = "";

    public bool HasContent => ContentTitle.Length > 0;

    /// <summary>Selects the partition an issue is about.</summary>
    public void ShowIssue(IssueRow? issue)
    {
        if (issue?.Partition is { } p)
        {
            Select(p);
        }
    }

    public IReadOnlyList<LocalizedOption<DestinationDevice>> Devices { get; }

    public IReadOnlyList<LocalizedOption<DestinationCpu>> Cpus { get; }

    public IReadOnlyList<LocalizedOption<PartitionOwner>> Owners { get; }

    public IReadOnlyList<LocalizedOption<uint>> BootDevices { get; }

    public IReadOnlyList<string> ExceptionLevels { get; } = new[] { "EL0", "EL1", "EL2", "EL3" };

    public BootImage? Image => _session.Image;

    public bool HasImage => Image is not null;

    public bool IsZynqMP => Image?.Arch == BootArch.ZynqMP;

    /// <summary>Keys and options for checksums, signatures and encryption made on save.</summary>
    public SecurityViewModel Security { get; }

    public string Title => Image is null
        ? Loc.Get("Image_NoImage")
        : _session.DisplayName + (_session.IsDirty ? " •" : "");

    public string ArchText => Image is null ? "" : Loc.Get(Image.Arch == BootArch.Zynq ? "Arch_Zynq" : "Arch_ZynqMP");

    public string SizeText
    {
        get
        {
            if (Image is null)
            {
                return "";
            }

            try
            {
                var (_, size) = BootImageWriter.ComputeLayout(Image);
                return Loc.Format("Image_Summary", Image.Partitions.Count, Image.GetImages().Count, Formatting.Size(size));
            }
            catch (BootImageException)
            {
                return Loc.Format("Image_Summary", Image.Partitions.Count, Image.GetImages().Count, "—");
            }
        }
    }

    // ---- Status bar ----

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private InfoBarSeverity _statusSeverity = InfoBarSeverity.Informational;

    [ObservableProperty]
    private bool _isStatusOpen;

    private void ShowStatus(string text, InfoBarSeverity severity)
    {
        StatusText = text;
        StatusSeverity = severity;
        IsStatusOpen = true;
    }

    private void ShowError(Exception ex) => ShowStatus(ex.Message, InfoBarSeverity.Error);

    // ---- Selection and properties ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ReplaceCommand), nameof(ExtractCommand), nameof(RemoveCommand), nameof(MoveUpCommand), nameof(MoveDownCommand), nameof(ApplyPropertiesCommand))]
    private PartitionRowViewModel? _selectedRow;

    public bool HasSelection => SelectedRow is not null;

    [ObservableProperty]
    private string _editName = "";

    [ObservableProperty]
    private string _editLoad = "";

    [ObservableProperty]
    private string _editExec = "";

    [ObservableProperty]
    private string _editOffset = "";

    [ObservableProperty]
    private string _editAttributes = "";

    [ObservableProperty]
    private bool _editIsBootloader;

    [ObservableProperty]
    private LocalizedOption<DestinationDevice>? _editDevice;

    [ObservableProperty]
    private LocalizedOption<DestinationCpu>? _editCpu;

    [ObservableProperty]
    private int _editExceptionLevel;

    [ObservableProperty]
    private bool _editAArch32;

    [ObservableProperty]
    private bool _editTrustZone;

    [ObservableProperty]
    private bool _editEarlyHandoff;

    [ObservableProperty]
    private LocalizedOption<PartitionOwner>? _editOwner;

    [ObservableProperty]
    private string _attributesDescription = "";

    /// <summary>Checksum on save: MD5 (Zynq) or SHA3 (ZynqMP); attribute bits 12..14.</summary>
    [ObservableProperty]
    private bool _editChecksum;

    /// <summary>RSA authentication on save (attribute bit 15).</summary>
    [ObservableProperty]
    private bool _editAuthenticate;

    /// <summary>AES encryption on save.</summary>
    [ObservableProperty]
    private bool _editEncrypt;

    /// <summary>ZynqMP: the partition's AES key file (.nky).</summary>
    [ObservableProperty]
    private string _editAesKeyFile = "";

    /// <summary>The selected partition is kept as read (signed or encrypted): its protection can't be changed.</summary>
    public bool SelectedIsRaw => SelectedRow?.Partition.IsRaw ?? false;

    public bool CanEditProtection => HasSelection && !SelectedIsRaw;

    public string ChecksumLabel => Loc.Get(IsZynqMP ? "Prop_ChecksumSha3" : "Prop_ChecksumMd5");

    partial void OnEditChecksumChanged(bool value) => SyncAttributes();

    partial void OnEditAuthenticateChanged(bool value) => SyncAttributes();

    partial void OnSelectedRowChanged(PartitionRowViewModel? value) => LoadEditor();

    partial void OnEditDeviceChanged(LocalizedOption<DestinationDevice>? value) => SyncAttributes();

    partial void OnEditCpuChanged(LocalizedOption<DestinationCpu>? value) => SyncAttributes();

    partial void OnEditExceptionLevelChanged(int value) => SyncAttributes();

    partial void OnEditAArch32Changed(bool value) => SyncAttributes();

    partial void OnEditTrustZoneChanged(bool value) => SyncAttributes();

    partial void OnEditEarlyHandoffChanged(bool value) => SyncAttributes();

    partial void OnEditOwnerChanged(LocalizedOption<PartitionOwner>? value) => SyncAttributes();

    partial void OnEditAttributesChanged(string value)
    {
        if (_loading || Image is null || !TryParseHex(value, out ulong a) || a > uint.MaxValue)
        {
            return;
        }

        LoadAttributeFields((uint)a);
        AttributesDescription = Describe((uint)a);
    }

    private void LoadEditor()
    {
        _loading = true;
        try
        {
            var p = SelectedRow?.Partition;
            EditName = p?.ImageName ?? "";
            EditLoad = p is null ? "" : PartitionRowViewModel.Hex(p.LoadAddress);
            EditExec = p is null ? "" : PartitionRowViewModel.Hex(p.ExecAddress);
            EditOffset = p?.Offset is long o ? PartitionRowViewModel.Hex(o) : "";
            EditIsBootloader = p?.IsBootloader ?? false;
            EditAttributes = p is null ? "" : "0x" + p.Attributes.ToString("X8", CultureInfo.InvariantCulture);
            LoadAttributeFields(p?.Attributes ?? 0);
            AttributesDescription = p is null ? "" : Describe(p.Attributes);
            EditEncrypt = p?.Encrypt ?? false;
            EditAesKeyFile = p?.AesKeys is null ? "" : _aesKeyPaths.GetValueOrDefault(p.AesKeys, "");
            OnPropertyChanged(nameof(SelectedIsRaw));
            OnPropertyChanged(nameof(CanEditProtection));
            var info = p is null || Image is null ? null : PayloadInspector.Inspect(Image.Arch, p);
            ContentTitle = info?.Title ?? "";
            ContentDetails = info is null ? "" : (info.Details.TrimEnd() + (info.Problems.Count > 0 ? "\n\n" + string.Join("\n", info.Problems) : ""));
            OnPropertyChanged(nameof(ContentTitle));
            OnPropertyChanged(nameof(ContentDetails));
            OnPropertyChanged(nameof(HasContent));
        }
        finally
        {
            _loading = false;
        }
    }

    private void LoadAttributeFields(uint a)
    {
        bool was = _loading;
        _loading = true;
        try
        {
            var arch = Image?.Arch ?? BootArch.Zynq;
            EditDevice = Devices.FirstOrDefault(d => d.Value == PA.GetDestinationDevice(arch, a));
            EditCpu = Cpus.FirstOrDefault(c => (uint)c.Value == PA.Get(a, PA.DestCpuShift, 0xF));
            EditExceptionLevel = (int)PA.Get(a, PA.ExceptionLevelShift, 3);
            EditAArch32 = PA.Get(a, PA.ExecState32Shift, 1) != 0;
            EditTrustZone = PA.Get(a, PA.TrustZoneShift, 1) != 0;
            EditEarlyHandoff = PA.Get(a, PA.EarlyHandoffShift, 1) != 0;
            EditOwner = Owners.FirstOrDefault(o => (uint)o.Value == PA.Get(a, PA.OwnerShift, 3));
            EditChecksum = PA.ChecksumType(a) != 0;
            EditAuthenticate = PA.IsAuthenticated(a);
        }
        finally
        {
            _loading = was;
        }
    }

    /// <summary>Structured fields changed: rebuild the attribute word from them.</summary>
    private void SyncAttributes()
    {
        if (_loading || Image is null || !TryParseHex(EditAttributes, out ulong parsed))
        {
            return;
        }

        var arch = Image.Arch;
        uint a = (uint)parsed;
        if (EditDevice is not null)
        {
            a = PA.SetDestinationDevice(arch, a, EditDevice.Value);
        }

        if (EditOwner is not null)
        {
            a = PA.Set(a, PA.OwnerShift, 3, (uint)EditOwner.Value);
        }

        if (arch == BootArch.ZynqMP)
        {
            if (EditCpu is not null)
            {
                a = PA.Set(a, PA.DestCpuShift, 0xF, (uint)EditCpu.Value);
            }

            a = PA.Set(a, PA.ExceptionLevelShift, 3, (uint)Math.Clamp(EditExceptionLevel, 0, 3));
            a = PA.Set(a, PA.ExecState32Shift, 1, EditAArch32 ? 1u : 0u);
            a = PA.Set(a, PA.TrustZoneShift, 1, EditTrustZone ? 1u : 0u);
            a = PA.Set(a, PA.EarlyHandoffShift, 1, EditEarlyHandoff ? 1u : 0u);
        }

        if (SelectedRow?.Partition is { IsRaw: false })
        {
            a = PA.Set(a, PA.ChecksumShift, 7, EditChecksum ? (arch == BootArch.Zynq ? 1u : 3u) : 0u);
            a = PA.Set(a, PA.RsaShift, 1, EditAuthenticate ? 1u : 0u);
        }

        _loading = true;
        EditAttributes = "0x" + a.ToString("X8", CultureInfo.InvariantCulture);
        _loading = false;
        AttributesDescription = Describe(a);
    }

    private string Describe(uint a) =>
        string.Join("\n", PA.Describe(Image?.Arch ?? BootArch.Zynq, a).Select(x => $"{x.Name}: {x.Value}"));

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ApplyProperties()
    {
        if (Image is null || SelectedRow is null)
        {
            return;
        }

        try
        {
            var p = SelectedRow.Partition;
            var group = BootImageEditor.GroupOf(Image, p);
            ulong load = ParseHex(EditLoad, Loc.Get("Prop_Load"));
            ulong exec = ParseHex(EditExec, Loc.Get("Prop_Exec"));
            ulong attributes = ParseHex(EditAttributes, Loc.Get("Prop_Attributes"));
            long? offset = string.IsNullOrWhiteSpace(EditOffset) ? null : (long)ParseHex(EditOffset, Loc.Get("Prop_Offset"));
            if (attributes > uint.MaxValue || (Image.Arch == BootArch.Zynq && (load > uint.MaxValue || exec > uint.MaxValue)))
            {
                throw new BootImageException(Loc.Get("Error_ValueTooLarge"));
            }

            string name = EditName.Trim();
            if (name.Length == 0)
            {
                throw new BootImageException(Loc.Get("Error_EmptyName"));
            }

            if (EditIsBootloader != p.IsBootloader)
            {
                BootImageEditor.SetBootloader(Image, p, EditIsBootloader);
            }

            p.LoadAddress = load;
            p.ExecAddress = exec;
            foreach (var g in group)
            {
                g.ImageName = name;
                g.Attributes = (uint)attributes;
            }

            group[0].Offset = offset;
            if (!p.IsRaw)
            {
                AesKeyFile? keys = null;
                if (EditEncrypt && Image.Arch == BootArch.ZynqMP)
                {
                    keys = string.IsNullOrWhiteSpace(EditAesKeyFile) && p.AesKeys is { } current ? current : LoadAesKeyFile(EditAesKeyFile);
                }

                foreach (var g in group)
                {
                    g.Encrypt = EditEncrypt;
                    g.AesKeys = keys;
                }
            }

            _session.MarkChanged();
            Select(p);
            ShowStatus(Loc.Get("Status_Applied"), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or FormatException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    // ---- AES key files (ZynqMP: one per partition) ----

    /// <summary>Where each loaded key file came from (shown in the editor).</summary>
    private readonly Dictionary<AesKeyFile, string> _aesKeyPaths = new(ReferenceEqualityComparer.Instance);

    private const string KeyFileFilter = "AES key file (*.nky)|*.nky|All files (*.*)|*.*";

    private AesKeyFile LoadAesKeyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new BootImageException(Loc.Get("Error_AesKeyFileNeeded"));
        }

        var existing = _aesKeyPaths.FirstOrDefault(kv => string.Equals(kv.Value, path, StringComparison.OrdinalIgnoreCase)).Key;
        if (existing is not null)
        {
            return existing;
        }

        var keys = AesKeyFile.Parse(File.ReadAllText(path), Path.GetFileName(path));
        _aesKeyPaths[keys] = path;
        return keys;
    }

    [RelayCommand]
    private void BrowseAesKeyFile()
    {
        if (_dialogs.OpenFile(KeyFileFilter) is { } path)
        {
            EditAesKeyFile = path;
        }
    }

    /// <summary>Creates a key file with new random keys; Key 0 and IV 0 are those of the image's other key files.</summary>
    [RelayCommand]
    private void NewAesKeyFile()
    {
        if (Image is null || _dialogs.SaveFile(KeyFileFilter, (SelectedRow?.Partition.ImageName is { } n ? Path.GetFileNameWithoutExtension(n) : "key") + ".nky") is not { } target)
        {
            return;
        }

        Run(() =>
        {
            var shared = Image.Partitions.Select(p => p.AesKeys).FirstOrDefault(k => k is not null);
            var keys = Image.Arch == BootArch.Zynq ? AesKeyFile.NewZynq() : AesKeyFile.NewZynqMP(shared?.Keys[0], shared?.Ivs[0], 1);
            File.WriteAllText(target.Path, keys.ToText());
            _aesKeyPaths[keys] = target.Path;
            EditAesKeyFile = target.Path;
            ShowStatus(Loc.Format("Status_KeyFileCreated", Path.GetFileName(target.Path)), InfoBarSeverity.Success);
        });
    }

    // ---- Header ----

    [ObservableProperty]
    private string _headerWord44 = "";

    [ObservableProperty]
    private LocalizedOption<uint>? _bootDevice;

    public string KeySourceText => Image is null ? "" : "0x" + Image.Header.KeySource.ToString("X8", CultureInfo.InvariantCulture)
        + (Image.Header.KeySource == 0 ? " — " + Loc.Get("Header_NotEncrypted") : "");

    public string Word44Label => Loc.Get(IsZynqMP ? "Header_FsblAttributes" : "Header_QspiConfig");

    public string RegisterInitText => Image is null ? "" : Loc.Format("Header_RegInitCount", Image.Header.GetRegisterInit(Image.Arch).Count);

    public string PmuText => Image?.PmuFirmware is { } pmu ? Loc.Format("Header_PmuPresent", Formatting.Size(pmu.Length)) : Loc.Get("Header_PmuAbsent");

    public bool HasPmu => Image?.PmuFirmware is not null;

    [RelayCommand]
    private void ApplyHeader()
    {
        if (Image is null)
        {
            return;
        }

        try
        {
            ulong w = ParseHex(HeaderWord44, Word44Label);
            if (w > uint.MaxValue)
            {
                throw new BootImageException(Loc.Get("Error_ValueTooLarge"));
            }

            Image.Header.Attributes = (uint)w;
            if (IsZynqMP && BootDevice is not null)
            {
                Image.BootDevice = BootDevice.Value;
            }

            _session.MarkChanged();
            ShowStatus(Loc.Get("Status_Applied"), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or FormatException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand]
    private void ImportRegisterInit()
    {
        if (Image is not { } image || _dialogs.OpenFile("Register init (*.int)|*.int|All files (*.*)|*.*") is not { } path)
        {
            return;
        }

        Run(() =>
        {
            image.Header.SetRegisterInit(image.Arch, RegisterInitFile.Parse(File.ReadAllText(path)));
            _session.MarkChanged();
        });
    }

    [RelayCommand]
    private void ExportRegisterInit()
    {
        if (Image is not { } image || _dialogs.SaveFile("Register init (*.int)|*.int", "regs.int") is not { } target)
        {
            return;
        }

        Run(() => File.WriteAllText(target.Path, RegisterInitFile.Format(image.Header.GetRegisterInit(image.Arch)), Encoding.ASCII));
    }

    [RelayCommand]
    private void ClearRegisterInit()
    {
        if (Image is null)
        {
            return;
        }

        Image.Header.SetRegisterInit(Image.Arch, Array.Empty<RegisterInit>());
        _session.MarkChanged();
    }

    [RelayCommand]
    private void LoadPmu()
    {
        if (Image is not { } image || _dialogs.OpenFile("PMU firmware (*.elf;*.bin)|*.elf;*.bin|All files (*.*)|*.*") is not { } path)
        {
            return;
        }

        Run(() =>
        {
            BootImageEditor.SetPmuFirmware(image, File.ReadAllBytes(path));
            _session.MarkChanged();
        });
    }

    [RelayCommand]
    private void ExtractPmu()
    {
        if (Image?.PmuFirmware is not { } pmu || _dialogs.SaveFile("ELF (*.elf)|*.elf|Binary (*.bin)|*.bin", "pmufw.elf") is not { } target)
        {
            return;
        }

        Run(() => File.WriteAllBytes(target.Path, target.FilterIndex == 1 ? PartitionContent.PmuElf(pmu) : pmu));
    }

    [RelayCommand]
    private void RemovePmu()
    {
        if (Image is null)
        {
            return;
        }

        Image.PmuFirmware = null;
        _session.MarkChanged();
    }

    // ---- File commands ----

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (!await ConfirmDiscardAsync() || _dialogs.OpenFile(ImageFilter) is not { } path)
        {
            return;
        }

        OpenFile(path);
    }

    /// <summary>Opens a boot image (also used for drag and drop and the command line).</summary>
    public void OpenFile(string path)
    {
        try
        {
            var result = _session.Open(path);
            ShowStatus(Loc.Format("Status_Opened", Path.GetFileName(path), ArchText, result.Image.Partitions.Count),
                result.Image.Warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand]
    private async Task NewZynqAsync()
    {
        if (await ConfirmDiscardAsync())
        {
            _session.New(BootArch.Zynq);
            ShowStatus(Loc.Get("Status_New"), InfoBarSeverity.Informational);
        }
    }

    [RelayCommand]
    private async Task NewZynqMPAsync()
    {
        if (await ConfirmDiscardAsync())
        {
            _session.New(BootArch.ZynqMP);
            ShowStatus(Loc.Get("Status_New"), InfoBarSeverity.Informational);
        }
    }

    private bool CanSave() => Image is not null;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (_session.FilePath is null)
        {
            await SaveAsAsync();
            return;
        }

        await SaveToAsync(_session.FilePath);
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsAsync()
    {
        if (_dialogs.SaveFile(ImageFilter, _session.DisplayName, _session.FilePath is null ? null : Path.GetDirectoryName(_session.FilePath)) is { } target)
        {
            await SaveToAsync(target.Path);
        }
    }

    private async Task SaveToAsync(string path)
    {
        if (Image is null)
        {
            return;
        }

        if (Image.UsesSecurity && !await _dialogs.ConfirmAsync(Loc.Get("Confirm_SecureTitle"), Loc.Get("Confirm_SecureMessage"), Loc.Get("Confirm_SaveAnyway")))
        {
            return;
        }

        int errors = Issues.Count(i => i.Severity == CheckSeverity.Error);
        if (errors > 0 && !App.IsSmokeTest
            && !await _dialogs.ConfirmAsync(Loc.Get("Confirm_ErrorsTitle"), Loc.Format("Confirm_ErrorsMessage", errors), Loc.Get("Confirm_SaveAnyway")))
        {
            return;
        }

        try
        {
            var result = _session.Save(path);
            Refresh();
            var text = Loc.Format("Status_Saved", Path.GetFileName(path), Formatting.Size(result.Bytes.Length));
            if (result.Warnings.Count > 0)
            {
                text += "\n" + string.Join("\n", result.Warnings);
            }

            ShowStatus(text, result.Warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Unpack()
    {
        if (Image is null || _dialogs.PickFolder(Loc.Get("Image_UnpackTitle")) is not { } folder)
        {
            return;
        }

        try
        {
            string bif = BifUnpacker.UnpackToFolder(Image, folder, out var warnings);
            var text = Loc.Format("Status_Unpacked", bif);
            if (warnings.Count > 0)
            {
                text += "\n" + string.Join("\n", warnings);
            }

            ShowStatus(text, warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    // ---- Partition commands ----

    [RelayCommand]
    private void Add() => AddWith(new AddOptions());

    [RelayCommand]
    private void AddBootloader() => AddWith(new AddOptions { Bootloader = true });

    [RelayCommand]
    private void AddBitstream() => AddWith(new AddOptions { Device = DestinationDevice.PL });

    private void AddWith(AddOptions options)
    {
        if (Image is null)
        {
            _session.New(BootArch.Zynq);
        }

        if (_dialogs.OpenFile(AnyFilter) is not { } path)
        {
            return;
        }

        AddFiles(new[] { path }, options);
    }

    /// <summary>Drag and drop: one boot image opens it, anything else is added to the open image.</summary>
    public async Task DropAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1 && IsBootImageFile(paths[0]))
        {
            if (await ConfirmDiscardAsync())
            {
                OpenFile(paths[0]);
            }

            return;
        }

        if (Image is null)
        {
            ShowStatus(Loc.Get("Status_OpenFirst"), InfoBarSeverity.Warning);
            return;
        }

        AddFiles(paths.Where(File.Exists));
    }

    private static bool IsBootImageFile(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var head = new byte[BootLayout.HeaderSize];
            return f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && BootImageReader.LooksLikeBootImage(head);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Adds files as new images after the selected one (drag and drop too).</summary>
    public void AddFiles(IEnumerable<string> paths, AddOptions? options = null)
    {
        if (Image is null)
        {
            return;
        }

        try
        {
            BootPartition? last = null;
            foreach (var path in paths)
            {
                int? at = SelectedRow is null ? null : Image.Partitions.IndexOf(BootImageEditor.GroupOf(Image, SelectedRow.Partition)[^1]) + 1;
                var parts = BootImageEditor.AddFile(Image, File.ReadAllBytes(path), path, options ?? new AddOptions(), at);
                last = parts[^1];
            }

            _session.MarkChanged();
            if (last is not null)
            {
                Select(last);
            }

            ShowStatus(Loc.Get("Status_Added"), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Replace()
    {
        if (Image is null || SelectedRow is null || _dialogs.OpenFile(AnyFilter) is not { } path)
        {
            return;
        }

        try
        {
            var parts = BootImageEditor.ReplaceImage(Image, SelectedRow.Partition, File.ReadAllBytes(path), path);
            _session.MarkChanged();
            Select(parts[0]);
            ShowStatus(Loc.Format("Status_Replaced", parts[0].ImageName, Path.GetFileName(path)), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Extract()
    {
        if (Image is null || SelectedRow is null)
        {
            return;
        }

        var p = SelectedRow.Partition;
        var formats = PartitionContent.FormatsFor(Image.Arch, p);
        string filter = string.Join("|", formats.Select(f => $"{Loc.Get(FormatKey(f))} (*{PartitionContent.Extension(f)})|*{PartitionContent.Extension(f)}"));
        if (_dialogs.SaveFile(filter, PartitionContent.SuggestFileName(p, formats[0])) is not { } target)
        {
            return;
        }

        try
        {
            var format = formats[Math.Clamp(target.FilterIndex - 1, 0, formats.Count - 1)];
            var bytes = PartitionContent.Export(Image, p, format);
            File.WriteAllBytes(target.Path, bytes);
            ShowStatus(Loc.Format("Status_Extracted", Path.GetFileName(target.Path), Formatting.Size(bytes.Length)), InfoBarSeverity.Success);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException)
        {
            ShowError(ex);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task RemoveAsync()
    {
        if (Image is null || SelectedRow is null)
        {
            return;
        }

        var p = SelectedRow.Partition;
        if (!await _dialogs.ConfirmAsync(Loc.Get("Confirm_RemoveTitle"), Loc.Format("Confirm_RemoveMessage", p.ImageName), Loc.Get("Image_Remove"), destructive: true))
        {
            return;
        }

        int index = Image.Partitions.IndexOf(p);
        BootImageEditor.RemoveImage(Image, p);
        _session.MarkChanged();
        if (Image.Partitions.Count > 0)
        {
            Select(Image.Partitions[Math.Min(index, Image.Partitions.Count - 1)]);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MoveDown() => Move(+1);

    private void Move(int direction)
    {
        if (Image is null || SelectedRow is null)
        {
            return;
        }

        var p = SelectedRow.Partition;
        if (BootImageEditor.MoveImage(Image, p, direction))
        {
            _session.MarkChanged();
            Select(p);
        }
    }

    // ---- Helpers ----

    /// <summary>Checksums and signatures of the file as it is on disk (only while the image is unchanged).</summary>
    private void AddVerification(BootImage image)
    {
        if (_session.IsDirty || _session.Verification is not { HasSecurity: true } report)
        {
            return;
        }

        foreach (var item in report.Items.Where(i => i.Status == VerifyStatus.Invalid))
        {
            var partition = item.Partition is int index && index < image.Partitions.Count ? image.Partitions[index] : null;
            Issues.Add(new IssueRow(CheckSeverity.Error, Loc.Format("Check_VerifyFailed", item.Target, item.What, item.Detail), partition));
        }

        int valid = report.Items.Count(i => i.Status == VerifyStatus.Valid);
        if (report.AllValid)
        {
            Issues.Add(new IssueRow(CheckSeverity.Info, Loc.Format("Check_VerifyOk", valid), null));
        }

        if (report.PpkHash is { } ppk)
        {
            Issues.Add(new IssueRow(CheckSeverity.Info, Loc.Format("Check_PpkHash", report.PpkHashAlgorithm, ppk), null));
        }
    }

    private void Refresh()
    {
        var selected = SelectedRow?.Partition;
        Rows.Clear();
        Issues.Clear();
        if (Image is { } image)
        {
            IReadOnlyList<long>? positions = null;
            try
            {
                positions = BootImageWriter.ComputeLayout(image).Positions;
            }
            catch (BootImageException)
            {
                positions = null; // the checks below report the reason
            }

            for (int i = 0; i < image.Partitions.Count; i++)
            {
                Rows.Add(new PartitionRowViewModel(image, image.Partitions[i], i, positions?[i]));
            }

            foreach (var issue in BootImageValidator.Validate(image).OrderBy(i => i.Severity))
            {
                string key = "Check_" + issue.Code;
                string text = Loc.Format(key, issue.Args.Cast<object?>().ToArray());
                var partition = issue.Partition is int index && index < image.Partitions.Count ? image.Partitions[index] : null;
                Issues.Add(new IssueRow(issue.Severity, text, partition));
            }

            foreach (var w in image.Warnings)
            {
                Issues.Add(new IssueRow(CheckSeverity.Warning, w, null));
            }

            AddVerification(image);

            _loading = true;
            HeaderWord44 = "0x" + image.Header.Attributes.ToString("X8", CultureInfo.InvariantCulture);
            BootDevice = BootDevices.FirstOrDefault(d => d.Value == image.BootDevice);
            _loading = false;
        }

        OnPropertyChanged(string.Empty);
        SaveCommand.NotifyCanExecuteChanged();
        SaveAsCommand.NotifyCanExecuteChanged();
        UnpackCommand.NotifyCanExecuteChanged();
        if (selected is not null)
        {
            Select(selected);
        }
    }

    private void Select(BootPartition p) => SelectedRow = Rows.FirstOrDefault(r => ReferenceEquals(r.Partition, p));

    private async Task<bool> ConfirmDiscardAsync() =>
        !_session.IsDirty || await _dialogs.ConfirmAsync(Loc.Get("Confirm_DiscardTitle"), Loc.Get("Confirm_DiscardMessage"), Loc.Get("Confirm_Discard"), destructive: true);

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException or FormatException)
        {
            ShowError(ex);
        }
    }

    private static string FormatKey(ExportFormat format) => "Format_" + format;

    private static bool TryParseHex(string text, out ulong value)
    {
        string s = text.Trim().Replace("_", "", StringComparison.Ordinal);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }

        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static ulong ParseHex(string text, string field)
    {
        if (!TryParseHex(text, out ulong v))
        {
            throw new FormatException(Loc.Format("Error_BadHex", field, text));
        }

        return v;
    }
}
