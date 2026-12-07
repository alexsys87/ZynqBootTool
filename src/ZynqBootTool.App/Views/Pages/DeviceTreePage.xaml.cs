using System.Windows.Controls;
using System.Windows.Input;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class DeviceTreePage : Page
{
    private readonly DeviceTreePageViewModel _viewModel;

    public DeviceTreePage(DeviceTreePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        viewModel.GoToLineRequested += (_, line) => GoToLine(line);
    }

    private void OnDiagnosticDoubleClick(object sender, MouseButtonEventArgs e) =>
        _viewModel.GoToLine(DiagnosticsList.SelectedItem as DiagnosticRow);

    /// <summary>Puts the caret at the start of a 1-based line and scrolls to it.</summary>
    private void GoToLine(int line)
    {
        int index = line - 1;
        if (index < 0 || index >= DtsBox.LineCount)
        {
            return;
        }

        int start = DtsBox.GetCharacterIndexFromLineIndex(index);
        DtsBox.Focus();
        DtsBox.Select(start, DtsBox.GetLineLength(index));
        DtsBox.ScrollToLine(index);
    }
}
