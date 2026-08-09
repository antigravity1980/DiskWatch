using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using DiskWatch.ViewModels;

namespace DiskWatch;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        SetTaskbarIcon();
    }

    private void SetTaskbarIcon()
    {
        try
        {
            var exePath = AppContext.BaseDirectory;
            var icoFile = Path.Combine(exePath, "Assets", "app_icon.ico");
            if (File.Exists(icoFile))
            {
                Icon = BitmapFrame.Create(new Uri(icoFile, UriKind.Absolute));
            }
        }
        catch { }
    }
}
