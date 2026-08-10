using System.ComponentModel;

namespace DiskWatch.ViewModels;

public sealed class Strings : INotifyPropertyChanged
{
    private string _language = "ru-RU";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void SetLanguage(string language) { _language = language; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); }
    private bool Ru => _language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);

    public string Title => Ru ? "Здоровье дисков" : "Disk Health";
    public string Refresh => Ru ? "Обновить" : "Refresh";
    public string ShowInTray => Ru ? "Показывать иконку в системном трее" : "Show icon in system tray";
    public string AutoStartWithWindows => Ru ? "Автозапуск при старте Windows" : "Run at Windows startup";
    public string TrayDiskSelectorLabel => Ru ? "Диск в трее:" : "Tray Disk:";
    public string TrayAutoMin => Ru ? "Худший показатель (Все диски)" : "Lowest Metric (All Disks)";
    public string TrayMetricLabel => Ru ? "Показывать в трее:" : "Tray Metric:";
    public string TrayMetricHealth => Ru ? "Здоровье диска (%)" : "Disk Health (%)";
    public string TrayMetricTemp => Ru ? "Температуру диска (°C)" : "Disk Temperature (°C)";
    public string PrivacyNote => Ru ? "Данные читаются строго локально с оборудования и никуда не передаются." : "Data is read locally from hardware and never transmitted.";
    public string Disk => Ru ? "Диск" : "Disk";
    public string Health => Ru ? "Здоровье" : "Health";
    public string Status => Ru ? "Состояние" : "Status";
    public string Type => Ru ? "Тип / шина" : "Type / bus";
    public string Capacity => Ru ? "Ёмкость" : "Capacity";
    public string Temperature => Ru ? "Температура" : "Temperature";
    public string PowerOnHours => Ru ? "Часы работы" : "Power-on hours";
    public string Firmware => Ru ? "Прошивка" : "Firmware";
    public string Errors => Ru ? "Ошибки чт./зап." : "Read/write errors";
}
