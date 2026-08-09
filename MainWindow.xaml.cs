using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using DiskWatch.ViewModels;

namespace DiskWatch;

public partial class MainWindow : Window
{
    [DllImport("shell32.dll", SetLastError = true)]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string AppID);

    public MainWindow(MainViewModel viewModel)
    {
        try { SetCurrentProcessExplicitAppUserModelID("DiskWatch.App.1"); } catch { }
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
