using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DiskWatch.Models;
using DiskWatch.Services;

namespace DiskWatch.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly SettingsService _settingsService;
    private readonly DiskProbeService _probe;
    private readonly AppSettings _settings;
    private string _statusText = "";
    private string _trimText = "";
    private bool _showInTray;
    private string _language;
    private bool _isLoading;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<bool>? TrayVisibilityChanged;
    public event EventHandler<string>? LanguageChanged;

    public ObservableCollection<DiskInfo> Disks { get; } = [];
    public Strings Strings { get; } = new();
    public RelayCommand RefreshCommand { get; }

    public MainViewModel(SettingsService settingsService, DiskProbeService probe)
    {
        _settingsService = settingsService; 
        _probe = probe; 
        _settings = settingsService.Load();
        _language = _settings.Language; 
        _showInTray = _settings.ShowInTray; 
        Strings.SetLanguage(_language);
        RefreshCommand = new RelayCommand(RefreshAsync, () => !IsLoading);
        StatusText = _language.StartsWith("ru") ? "Готово к проверке." : "Ready to check.";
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

    public string StatusText { get => _statusText; private set { _statusText = value; OnChanged(); } }
    public string TrimText { get => _trimText; private set { _trimText = value; OnChanged(); } }

    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        StatusText = _language.StartsWith("ru") ? "Чтение данных оборудования…" : "Reading hardware data…";
        try
        {
            var snapshot = await _probe.ReadAsync(CancellationToken.None);
            Disks.Clear();
            foreach (var disk in snapshot.Disks) Disks.Add(disk);
            TrimText = snapshot.TrimStatus;
            StatusText = snapshot.Disks.Count > 0
                ? (_language.StartsWith("ru") ? $"Найдено дисков: {snapshot.Disks.Count}." : $"Disks found: {snapshot.Disks.Count}.")
                : (_language.StartsWith("ru") ? "Диски не обнаружены." : "No disks detected.");
            if (snapshot.Warnings.Count > 0) StatusText += " " + snapshot.Warnings[0];
        }
        catch (Exception ex)
        {
            StatusText = (_language.StartsWith("ru") ? "Ошибка чтения: " : "Read error: ") + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Save() => _settingsService.Save(_settings);
    private void OnChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
