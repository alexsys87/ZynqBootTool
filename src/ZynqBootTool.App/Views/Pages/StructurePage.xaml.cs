using System.Windows.Controls;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class StructurePage : Page
{
    public StructurePage(StructurePageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
