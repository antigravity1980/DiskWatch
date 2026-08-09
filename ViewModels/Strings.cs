using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DiskWatch.ViewModels;

public sealed class Strings : INotifyPropertyChanged
{
    private string _language = "ru-RU";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void SetLanguage(string language) { _language = language; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); }
    private bool Ru => _language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
    public string Title => Ru ? "Здоровье дисков" : "Disk health";
    public string Refresh => Ru ? "Обновить" : "Refresh";
    public string ShowInTray => Ru ? "Показывать значок в системном трее" : "Show an icon in the system tray";
    public string PrivacyNote => Ru ? "Данные читаются только с этого компьютера и никуда не отправляются." : "Data is read only from this computer and is never sent anywhere.";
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
