using System.Windows;
using System.Windows.Controls;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class ComparePage : Page
{
    private readonly ComparePageViewModel _viewModel;

    public ComparePage(ComparePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        DragOver += OnDragOver;
        Drop += OnDrop;
    }

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _viewModel.Drop(files);
        }
    }
}
