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
            if (e.PropertyName is nameof(ImageSession.LastRead) or nameof(ImageSession.IsDirty))
            {
                OnPropertyChanged(string.Empty);
            }
        };
    }

    public string Report => _session.LastRead is { } r ? BootImageReport.Describe(r) : Loc.Get("Structure_Empty");

    public string Note => _session.LastRead is null
        ? ""
        : Loc.Format("Structure_Note", _session.DisplayName) + (_session.IsDirty ? " " + Loc.Get("Structure_Unsaved") : "");
}
