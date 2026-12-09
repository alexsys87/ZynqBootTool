using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ZynqBootTool.Core.Boot;
using ZynqBootTool.Core.Secure;

namespace ZynqBootTool.App.Services;

/// <summary>The boot image being edited, shared by the pages.</summary>
public sealed partial class ImageSession : ObservableObject
{
    /// <summary>Model being edited; null when nothing is open.</summary>
    [ObservableProperty]
    private BootImage? _image;

    /// <summary>File the image was opened from or last saved to; null for a new image.</summary>
    [ObservableProperty]
    private string? _filePath;

    [ObservableProperty]
    private bool _isDirty;

    /// <summary>Result of reading the file as it is on disk (headers for the structure page).</summary>
    [ObservableProperty]
    private ReadResult? _lastRead;

    /// <summary>Checksums and signatures of the file on disk (null for a new image).</summary>
    [ObservableProperty]
    private VerifyReport? _verification;

    /// <summary>Raised after the model changed (open, new, edit).</summary>
    public event EventHandler? ImageChanged;

    /// <summary>Asks the main window to show a page (for example after building an image).</summary>
    public event EventHandler<Type>? NavigationRequested;

    public string DisplayName => FilePath is null ? "BOOT.BIN" : Path.GetFileName(FilePath);

    public ReadResult Open(string path, BootArch? arch = null)
    {
        var bytes = File.ReadAllBytes(path);
        var result = BootImageReader.Read(bytes, arch);
        LastRead = result;
        Verification = BootImageVerifier.Verify(bytes, result);
        FilePath = path;
        Image = result.Image;
        IsDirty = false;
        OnPropertyChanged(nameof(DisplayName));
        ImageChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void New(BootArch arch)
    {
        Image = BootImage.CreateEmpty(arch);
        FilePath = null;
        LastRead = null;
        Verification = null;
        IsDirty = false;
        OnPropertyChanged(nameof(DisplayName));
        ImageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Writes the image; on success the file is read back for the structure page.</summary>
    public WriteResult Save(string path)
    {
        var image = Image ?? throw new InvalidOperationException("No image");
        var result = BootImageWriter.Write(image);
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, result.Bytes);
        File.Move(temp, path, overwrite: true);
        FilePath = path;
        IsDirty = false;
        LastRead = BootImageReader.Read(result.Bytes, image.Arch);
        Verification = BootImageVerifier.Verify(result.Bytes, LastRead);
        // Positions (and offsets relative to them) now refer to the saved file.
        for (int i = 0; i < image.Partitions.Count && i < LastRead.Image.Partitions.Count; i++)
        {
            var saved = LastRead.Image.Partitions[i];
            image.Partitions[i].SourcePosition = saved.SourcePosition;
            image.Partitions[i].ChecksumOffset = saved.ChecksumOffset;
            image.Partitions[i].AuthCertOffset = saved.AuthCertOffset;
        }

        OnPropertyChanged(nameof(DisplayName));
        return result;
    }

    /// <summary>Call after any edit of <see cref="Image"/>.</summary>
    public void MarkChanged()
    {
        IsDirty = true;
        ImageChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RequestNavigation(Type page) => NavigationRequested?.Invoke(this, page);
}
