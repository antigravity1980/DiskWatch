using System.IO;
using System.Text.Json;

namespace DiskWatch.Services;

public sealed class AppSettings
{
    public string Language { get; set; } = "ru-RU";
    public bool ShowInTray { get; set; } = true;
    public string SelectedTrayDiskSerial { get; set; } = "auto_min";
    public string TrayMetricType { get; set; } = "health"; // "health" or "temperature"
    public bool AutoStartWithWindows { get; set; } = false;
}

public sealed class SettingsService
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "DiskWatch.settings.json");

    public AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? new AppSettings(); }
        catch { return new AppSettings(); }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(settings));
        }
        catch { /* Settings optional */ }
    }
}
