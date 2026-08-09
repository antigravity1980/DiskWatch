using System.IO;
using System.Text.Json;

namespace DiskWatch.Services;

public sealed class AppSettings
{
    public string Language { get; set; } = "ru-RU";
    public bool ShowInTray { get; set; } = true;
}

public sealed class SettingsService
{
    // Keep the portable application's preferences beside the executable.
    // If this directory is read-only, saving simply becomes unavailable.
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
        catch { /* Settings are optional; do not interrupt monitoring. */ }
    }
}
