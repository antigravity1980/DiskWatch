using System.Windows;
using DiskWatch.ViewModels;

namespace DiskWatch;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
