namespace DiskWatch.Models;

public sealed class VolumeInfo
{
    public string Letter { get; init; } = "";
    public string Label { get; init; } = "";
    public string FreeSpace { get; init; } = "";
    public string TotalSize { get; init; } = "";
    public double FreePercentage { get; init; }
    public string DisplayText => string.IsNullOrWhiteSpace(Label) 
        ? $"{Letter} ({FreeSpace} free of {TotalSize})"
        : $"{Letter} [{Label}] ({FreeSpace} free of {TotalSize})";
}

public sealed class DiskInfo
{
    public string Name { get; init; } = "—";
    public string SerialNumber { get; init; } = "—";
    public string Status { get; init; } = "Healthy";
    public string TypeBadge { get; init; } = "SSD";
    public string Capacity { get; init; } = "—";
    public int? HealthPercent { get; init; }
    public string HealthDisplay { get; init; } = "—";
    public string HealthColor { get; init; } = "#00E676";
    public string Temperature { get; init; } = "—";
    public int? TemperatureValue { get; init; }
    public string TemperatureColor { get; init; } = "#00E676";
    public string PowerOnHours { get; init; } = "—";
    public string Firmware { get; init; } = "—";
    public string ErrorSummary { get; init; } = "—";
    public List<VolumeInfo> Volumes { get; init; } = [];
    public bool HasVolumes => Volumes.Count > 0;
}

public sealed class DiskSnapshot
{
    public List<DiskInfo> Disks { get; init; } = [];
    public string TrimStatus { get; init; } = "—";
    public List<string> Warnings { get; init; } = [];
}
