using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using DiskWatch.Services;
using DiskWatch.ViewModels;

namespace DiskWatch;

public partial class App : System.Windows.Application
{
    private static bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool startMinimized = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        // Enforce UAC Administrator Elevation on Startup
        if (!IsAdministrator())
        {
            try
            {
                var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    string args = startMinimized ? "--autostart" : "";
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = args,
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    Process.Start(psi);
                }
            }
            catch
            {
                // User declined UAC elevation
            }
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var settingsService = new SettingsService();
        var probe = new DiskProbeService();
        var viewModel = new MainViewModel(settingsService, probe);

        TrayService? trayService = null;
        var mainWindow = new MainWindow(viewModel);

        trayService = new TrayService(viewModel, () =>
        {
            mainWindow.Show();
            mainWindow.WindowState = WindowState.Normal;
            mainWindow.Activate();
        }, ExitApp);

        mainWindow.Closing += (sender, args) =>
        {
            if (!_isExiting && viewModel.ShowInTray)
            {
                args.Cancel = true;
                mainWindow.Hide();
                trayService.SetVisible(true);
            }
        };

        viewModel.TrayVisibilityChanged += (_, showInTray) =>
        {
            trayService.SetVisible(showInTray);
        };

        if (startMinimized)
        {
            trayService.SetVisible(true);
        }
        else
        {
            trayService.SetVisible(viewModel.ShowInTray);
            mainWindow.Show();
        }

        _ = viewModel.RefreshAsync();
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static void ExitApp()
    {
        _isExiting = true;
        System.Windows.Application.Current.Shutdown();
    }
}
