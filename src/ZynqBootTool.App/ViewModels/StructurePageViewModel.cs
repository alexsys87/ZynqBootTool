using CommunityToolkit.Mvvm.ComponentModel;
using ZynqBootTool.App.Localization;
using ZynqBootTool.App.Services;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.App.ViewModels;

/// <summary>Header dump of the file on disk (like <c>bootgen -read</c>).</summary>
public sealed partial class StructurePageViewModel : LocalizedViewModel
{
    private readonly ImageSession _session;

    public StructurePageViewModel(ImageSession session)
    {
        _session = session;
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ImageSession.LastRead) or nameof(ImageSession.IsDirty) or nameof(ImageSession.Verification))
            {
                OnPropertyChanged(string.Empty);
            }
        };
    }

    public string Report => _session.LastRead is { } r
        ? BootImageReport.Describe(r) + Contents(r.Image) + Security(_session.Verification)
        : Loc.Get("Structure_Empty");

    /// <summary>Checksums and signatures, like the "verify" command of the CLI.</summary>
    private static string Security(ZynqBootTool.Core.Secure.VerifyReport? report)
    {
        if (report is null)
        {
            return "";
        }

        var lines = ZynqBootTool.Core.Secure.BootImageVerifier.Report(report).TrimEnd().Split('\n');
        return "\nCHECKSUMS AND SIGNATURES\n" + string.Concat(lines.Select(l => "  " + l + "\n"));
    }

    /// <summary>What each partition holds (DTB, FIT, uImage, bitstream), like the "info" command of the CLI.</summary>
    private static string Contents(BootImage image)
    {
        var sb = new System.Text.StringBuilder("\nCONTENTS\n");
        for (int i = 0; i < image.Partitions.Count; i++)
        {
            var p = image.Partitions[i];
            if (ZynqBootTool.Core.Payload.PayloadInspector.Inspect(image.Arch, p) is not { } info)
            {
                continue;
            }

            sb.Append("  #").Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(' ').Append(p.ImageName).Append(": ").Append(info.Title).Append('\n');
            foreach (var line in info.Details.TrimEnd().Split('\n'))
            {
                sb.Append("      ").Append(line.TrimEnd('\r')).Append('\n');
            }

            foreach (var problem in info.Problems)
            {
                sb.Append("      ! ").Append(problem).Append('\n');
            }
        }

        return sb.ToString();
    }

    public string Note => _session.LastRead is null
        ? ""
        : Loc.Format("Structure_Note", _session.DisplayName) + (_session.IsDirty ? " " + Loc.Get("Structure_Unsaved") : "");
}
