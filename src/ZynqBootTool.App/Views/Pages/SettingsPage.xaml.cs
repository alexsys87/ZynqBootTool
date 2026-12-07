using System.Windows.Controls;
using ZynqBootTool.App.ViewModels;

namespace ZynqBootTool.App.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
