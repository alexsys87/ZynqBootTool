using System.Windows;
using System.Windows.Controls;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class ImagePage : Page
{
    private readonly ImagePageViewModel _viewModel;

    public ImagePage(ImagePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnIssueDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _viewModel.ShowIssue(IssuesList.SelectedItem as IssueRow);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            await _viewModel.DropAsync(files);
        }
    }
}
