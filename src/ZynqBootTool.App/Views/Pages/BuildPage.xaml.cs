using System.Windows.Controls;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class BuildPage : Page
{
    public BuildPage(BuildPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
