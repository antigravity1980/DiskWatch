using System.Windows;
using DiskWatch.Services;
using DiskWatch.ViewModels;

namespace DiskWatch;

public partial class App : System.Windows.Application
{
    private TrayService? _tray;
    private MainWindow? _window;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var settings = new SettingsService();
        var viewModel = new MainViewModel(settings, new DiskProbeService());
        _window = new MainWindow(viewModel);
        _tray = new TrayService(viewModel, ShowWindow, ExitApplication);
        viewModel.TrayVisibilityChanged += (_, visible) => _tray.SetVisible(visible);
        _window.Closing += (_, args) =>
        {
            if (!_isExiting && viewModel.ShowInTray)
            {
                args.Cancel = true;
                _window.Hide();
            }
        };
        _tray.SetVisible(viewModel.ShowInTray);
        _window.Show();
        await viewModel.RefreshAsync();
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApplication()
    {
        _isExiting = true;
        _tray?.Dispose();
        Shutdown();
    }
}

