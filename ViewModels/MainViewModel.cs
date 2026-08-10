using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Windows.Threading;
using DiskWatch.Models;
using DiskWatch.Services;

namespace DiskWatch.ViewModels;

public sealed class TrayOptionItem
{
    public string Serial { get; init; } = "auto_min";
    public string DisplayText { get; init; } = "";
}

public sealed class TrayMetricOption
{
    public string MetricType { get; init; } = "health";
    public string DisplayText { get; init; } = "";
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly SettingsService _settingsService;
    private readonly DiskProbeService _probe;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _autoRefreshTimer;
    private string _statusText = "";
    private string _trimText = "";
    private bool _showInTray;
    private bool _autoStartWithWindows;
    private string _language;
    private bool _isLoading;
    private string _selectedTrayDiskSerial = "auto_min";
    private string _trayMetricType = "health";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<bool>? TrayVisibilityChanged;
    public event EventHandler<string>? LanguageChanged;
    public event EventHandler<List<DiskInfo>>? DisksUpdated;

    public ObservableCollection<DiskInfo> Disks { get; } = [];
    public ObservableCollection<TrayOptionItem> TrayOptions { get; } = [];
    public ObservableCollection<TrayMetricOption> TrayMetricOptions { get; } = [];
    public Strings Strings { get; } = new();
    public RelayCommand RefreshCommand { get; }
    public RelayCommand RunAsAdminCommand { get; }

    public bool IsAdmin
    {
        get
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
    }

    public bool IsNotAdmin => !IsAdmin;

    public MainViewModel(SettingsService settingsService, DiskProbeService probe)
    {
        _settingsService = settingsService;
        _probe = probe;
        _settings = settingsService.Load();
        _language = _settings.Language;
        _showInTray = _settings.ShowInTray;
        _autoStartWithWindows = _settings.AutoStartWithWindows;
        _selectedTrayDiskSerial = _settings.SelectedTrayDiskSerial ?? "auto_min";
        _trayMetricType = _settings.TrayMetricType ?? "health";

        Strings.SetLanguage(_language);
        RefreshCommand = new RelayCommand(RefreshAsync, () => !IsLoading);
        RunAsAdminCommand = new RelayCommand(RunAsAdminAsync);
        StatusText = _language.StartsWith("ru") ? "Готово к проверке." : "Ready to check.";
        RebuildMetricOptions();

        // Sync Registry AutoStart state
        SetRegistryAutoStart(_autoStartWithWindows);

        // Background Auto-Refresh Timer (every 60 seconds)
        _autoRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        _autoRefreshTimer.Tick += async (_, _) => await RefreshAsync();
        _autoRefreshTimer.Start();
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (_isLoading == value) return;
            _isLoading = value;
            OnChanged();
            RefreshCommand.RaiseCanExecuteChanged();
        }
    }

    public string Language
    {
        get => _language;
        set
        {
            if (_language == value || string.IsNullOrWhiteSpace(value)) return;
            _language = value;
            _settings.Language = value;
            Strings.SetLanguage(value);
            RebuildTrayOptions();
            RebuildMetricOptions();
            Save();
            OnChanged();
            LanguageChanged?.Invoke(this, value);
            StatusText = value.StartsWith("ru") ? "Язык изменён." : "Language changed.";
        }
    }

    public bool ShowInTray
    {
        get => _showInTray;
        set
        {
            if (_showInTray == value) return;
            _showInTray = value;
            _settings.ShowInTray = value;
            Save();
            OnChanged();
            TrayVisibilityChanged?.Invoke(this, value);
        }
    }

    public bool AutoStartWithWindows
    {
        get => _autoStartWithWindows;
        set
        {
            if (_autoStartWithWindows == value) return;
            _autoStartWithWindows = value;
            _settings.AutoStartWithWindows = value;
            SetRegistryAutoStart(value);
            Save();
            OnChanged();
        }
    }

    public string SelectedTrayDiskSerial
    {
        get => _selectedTrayDiskSerial;
        set
        {
            if (_selectedTrayDiskSerial == value) return;
            _selectedTrayDiskSerial = value;
            _settings.SelectedTrayDiskSerial = value;
            Save();
            OnChanged(nameof(SelectedTrayDiskSerial));
            DisksUpdated?.Invoke(this, Disks.ToList());
        }
    }

    public string TrayMetricType
    {
        get => _trayMetricType;
        set
        {
            if (_trayMetricType == value) return;
            _trayMetricType = value;
            _settings.TrayMetricType = value;
            Save();
            OnChanged(nameof(TrayMetricType));
            DisksUpdated?.Invoke(this, Disks.ToList());
        }
    }

    public string StatusText { get => _statusText; private set { _statusText = value; OnChanged(); } }
    public string TrimText { get => _trimText; private set { _trimText = value; OnChanged(); } }

    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        bool isRu = _language.StartsWith("ru");
        StatusText = isRu ? "Чтение данных оборудования…" : "Reading hardware data…";
        try
        {
            var snapshot = await _probe.ReadAsync(isRu, CancellationToken.None);
            Disks.Clear();
            foreach (var disk in snapshot.Disks) Disks.Add(disk);

            RebuildTrayOptions();
            TrimText = snapshot.TrimStatus;

            if (!IsAdmin)
            {
                StatusText = isRu
                    ? "⚠️ Внимание: Программа запущена без прав Администратора. Нажмите «Запустить от имени Администратора» выше."
                    : "⚠️ Warning: App running without Administrator rights. Click 'Run as Administrator' above.";
            }
            else
            {
                StatusText = snapshot.Disks.Count > 0
                    ? (isRu ? $"Найдено дисков: {snapshot.Disks.Count}." : $"Disks found: {snapshot.Disks.Count}.")
                    : (isRu ? "Диски не обнаружены." : "No disks detected.");
            }

            if (snapshot.Warnings.Count > 0) StatusText += " " + snapshot.Warnings[0];

            DisksUpdated?.Invoke(this, snapshot.Disks);
        }
        catch (Exception ex)
        {
            StatusText = (isRu ? "Ошибка чтения: " : "Read error: ") + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static void SetRegistryAutoStart(bool enable)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key != null)
            {
                var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    if (enable)
                    {
                        key.SetValue("DiskWatch", $"\"{exePath}\" --autostart");
                    }
                    else
                    {
                        key.DeleteValue("DiskWatch", false);
                    }
                }
            }
        }
        catch { }
    }

    private Task RunAsAdminAsync()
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
                System.Windows.Application.Current.Shutdown();
            }
        }
        catch
        {
            // User canceled UAC prompt
        }
        return Task.CompletedTask;
    }

    private void RebuildTrayOptions()
    {
        TrayOptions.Clear();
        TrayOptions.Add(new TrayOptionItem
        {
            Serial = "auto_min",
            DisplayText = Strings.TrayAutoMin
        });

        foreach (var d in Disks)
        {
            TrayOptions.Add(new TrayOptionItem
            {
                Serial = d.SerialNumber,
                DisplayText = d.TrayOptionText
            });
        }

        if (!TrayOptions.Any(x => x.Serial == SelectedTrayDiskSerial))
        {
            _selectedTrayDiskSerial = "auto_min";
            OnChanged(nameof(SelectedTrayDiskSerial));
        }
    }

    private void RebuildMetricOptions()
    {
        TrayMetricOptions.Clear();
        TrayMetricOptions.Add(new TrayMetricOption { MetricType = "health", DisplayText = Strings.TrayMetricHealth });
        TrayMetricOptions.Add(new TrayMetricOption { MetricType = "temperature", DisplayText = Strings.TrayMetricTemp });
    }

    private void Save() => _settingsService.Save(_settings);
    private void OnChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
