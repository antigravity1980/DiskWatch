using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using DiskWatch.Services;
using DiskWatch.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DiskWatch;

public partial class App : System.Windows.Application
{
    private static bool _isExiting;
    public static ServiceProvider Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Enforce UAC Administrator Elevation on Startup
        if (!IsAdministrator())
        {
            try
            {
                var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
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

        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection);
        Services = serviceCollection.BuildServiceProvider();

        var viewModel = Services.GetRequiredService<MainViewModel>();
        var trayService = Services.GetRequiredService<TrayService>();
        var mainWindow = Services.GetRequiredService<MainWindow>();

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

        trayService.SetVisible(viewModel.ShowInTray);
        mainWindow.Show();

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

    private void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<SettingsService>();
        services.AddSingleton<DiskProbeService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<TrayService>();
        services.AddSingleton<MainWindow>();
    }
}
