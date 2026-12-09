using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Secure;

namespace ZynqBootTool.App.ViewModels;

/// <summary>
/// "Security" card of the image page: RSA keys and options, AES key source (and the Zynq key file) used when the
/// image is saved; partitions ask for checksums, signatures and encryption in their own properties.
/// Keys are not stored in the image or in the settings.
/// </summary>
public sealed partial class SecurityViewModel : LocalizedViewModel
{
    private const string PemFilter = "RSA key (*.pem)|*.pem|All files (*.*)|*.*";
    private const string KeyFileFilter = "AES key file (*.nky)|*.nky|All files (*.*)|*.*";

    private readonly ImageSession _session;
    private readonly DialogService _dialogs;
    private readonly Action<string, bool> _status;

    public SecurityViewModel(ImageSession session, DialogService dialogs, Action<string, bool> status)
    {
        _session = session;
        _dialogs = dialogs;
        _status = status;
        KeySources = new[]
        {
            new LocalizedOption<AesKeySource>(AesKeySource.None, "Sec_KeySourceNone"),
            new LocalizedOption<AesKeySource>(AesKeySource.BbramRed, "Sec_KeySourceBbram"),
            new LocalizedOption<AesKeySource>(AesKeySource.EfuseRed, "Sec_KeySourceEfuse"),
        };
        _session.ImageChanged += (_, _) => LoadFromImage();
        LoadFromImage();
    }

    public IReadOnlyList<LocalizedOption<AesKeySource>> KeySources { get; }

    public IReadOnlyList<string> PpkSelections { get; } = new[] { "0", "1" };

    public bool IsZynqMP => _session.Image?.Arch == BootArch.ZynqMP;

    [ObservableProperty]
    private string _primaryKeyPath = "";

    [ObservableProperty]
    private string _secondaryKeyPath = "";

    [ObservableProperty]
    private string _spkId = "0x0";

    [ObservableProperty]
    private int _ppkSelect;

    [ObservableProperty]
    private bool _userEfuse;

    [ObservableProperty]
    private LocalizedOption<AesKeySource>? _keySource;

    [ObservableProperty]
    private string _zynqAesKeyPath = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPpkHash))]
    private string _ppkHash = "";

    public bool HasPpkHash => PpkHash.Length > 0;

    private BootImage? _loadedFor;

    /// <summary>Partitions kept as read with signatures or checksums (not encrypted) that can be unwrapped.</summary>
    public bool HasSignedPartitions => _session.Image is { } image && image.Partitions.Any(p => p.IsRaw && p.Raw!.EncryptedWords == p.Raw.UnencryptedWords);

    private void LoadFromImage()
    {
        OnPropertyChanged(nameof(IsZynqMP));
        OnPropertyChanged(nameof(HasSignedPartitions));
        if (ReferenceEquals(_loadedFor, _session.Image))
        {
            return; // an edit of the same image: keep what is being typed
        }

        _loadedFor = _session.Image;
        var s = _session.Image?.Security;
        PrimaryKeyPath = s?.PrimaryKey?.Name ?? "";
        SecondaryKeyPath = s?.SecondaryKey?.Name ?? "";
        SpkId = "0x" + (s?.SpkId ?? 0).ToString("X", CultureInfo.InvariantCulture);
        PpkSelect = (int)(s?.PpkSelect ?? 0);
        UserEfuse = s?.SpkSelect == SpkSelect.UserEfuse;
        KeySource = KeySources.First(k => k.Value == (s?.KeySource ?? AesKeySource.None));
        ZynqAesKeyPath = s?.AesKeys is null ? "" : "(BIF)";
        PpkHash = s?.PrimaryKey is { } ppk && _session.Image is { } img ? Hash(ppk, img.Arch) : "";
    }

    [RelayCommand]
    private void BrowsePrimary()
    {
        if (_dialogs.OpenFile(PemFilter, Loc.Get("Sec_Psk")) is { } path)
        {
            PrimaryKeyPath = path;
        }
    }

    [RelayCommand]
    private void BrowseSecondary()
    {
        if (_dialogs.OpenFile(PemFilter, Loc.Get("Sec_Ssk")) is { } path)
        {
            SecondaryKeyPath = path;
        }
    }

    [RelayCommand]
    private void BrowseZynqAesKey()
    {
        if (_dialogs.OpenFile(KeyFileFilter) is { } path)
        {
            ZynqAesKeyPath = path;
        }
    }

    [RelayCommand]
    private void NewZynqAesKey()
    {
        if (_dialogs.SaveFile(KeyFileFilter, "aes.nky") is not { } target)
        {
            return;
        }

        try
        {
            File.WriteAllText(target.Path, AesKeyFile.NewZynq().ToText());
            ZynqAesKeyPath = target.Path;
            _status(Loc.Format("Status_KeyFileCreated", Path.GetFileName(target.Path)), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status(ex.Message, false);
        }
    }

    /// <summary>Loads the keys and stores the settings in the image (used when it is saved).</summary>
    [RelayCommand]
    private void Apply()
    {
        if (_session.Image is not { } image)
        {
            return;
        }

        try
        {
            var s = image.Security ?? new SecuritySettings();
            s.PrimaryKey = LoadKey(PrimaryKeyPath, s.PrimaryKey);
            s.SecondaryKey = LoadKey(SecondaryKeyPath, s.SecondaryKey);
            s.PrimaryKey?.Check(image.Arch, needPrivate: true);
            s.SecondaryKey?.Check(image.Arch, needPrivate: true);
            s.SpkId = (uint)BootImageEditorParse(SpkId);
            s.PpkSelect = (uint)Math.Clamp(PpkSelect, 0, 1);
            s.SpkSelect = UserEfuse ? SpkSelect.UserEfuse : SpkSelect.SpkEfuse;
            s.KeySource = KeySource?.Value ?? AesKeySource.None;
            if (image.Arch == BootArch.Zynq)
            {
                s.AesKeys = string.IsNullOrWhiteSpace(ZynqAesKeyPath) ? null
                    : s.AesKeys is not null && !File.Exists(ZynqAesKeyPath) ? s.AesKeys
                    : AesKeyFile.Parse(File.ReadAllText(ZynqAesKeyPath), Path.GetFileName(ZynqAesKeyPath));
            }

            image.Security = s;
            PpkHash = s.PrimaryKey is { } ppk ? Hash(ppk, image.Arch) : "";
            _session.MarkChanged();
            _status(Loc.Get("Sec_Applied"), true);
        }
        catch (Exception ex) when (ex is BootImageException or IOException or UnauthorizedAccessException or FormatException)
        {
            _status(ex.Message, false);
        }
    }

    /// <summary>Signed or checksummed partitions become plain data again, to be edited and signed anew on save.</summary>
    [RelayCommand]
    private void Unprotect()
    {
        if (_session.Image is not { } image)
        {
            return;
        }

        int n = BootImageEditor.Unprotect(image);
        _session.MarkChanged();
        _status(Loc.Format("Sec_Unprotected", n), true);
    }

    /// <summary>A key from a path; the name of a key loaded before (for example from a BIF) keeps that key.</summary>
    private static RsaSigningKey? LoadKey(string path, RsaSigningKey? current)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (current is not null && path == current.Name && !File.Exists(path))
        {
            return current;
        }

        return RsaSigningKey.FromFile(path);
    }

    private static ulong BootImageEditorParse(string text)
    {
        string t = text.Trim();
        bool ok = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v)
            : ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        return ok && v <= uint.MaxValue ? v : throw new FormatException(Loc.Format("Error_NotNumber", Loc.Get("Sec_SpkId")));
    }

    /// <summary>The PPK hash for the eFuses (as bootgen -efuseppkbits writes it).</summary>
    private static string Hash(RsaSigningKey ppk, BootArch arch)
    {
        try
        {
            var block = ppk.CertificateKey(arch);
            return arch == BootArch.Zynq ? Convert.ToHexString(SHA256.HashData(block)) : Convert.ToHexString(Keccak384.Keccak(block));
        }
        catch (BootImageException)
        {
            return "";
        }
    }
}
