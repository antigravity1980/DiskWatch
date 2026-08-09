namespace DiskWatch.Models;

public sealed class DiskInfo
{
    public string Name { get; init; } = "—";
    public string Status { get; init; } = "—";
    public string Type { get; init; } = "—";
    public string Capacity { get; init; } = "—";
    public string HealthDisplay { get; init; } = "—";
    public string Temperature { get; init; } = "—";
    public string PowerOnHours { get; init; } = "—";
    public string Firmware { get; init; } = "—";
    public string ErrorSummary { get; init; } = "—";
}

public sealed class DiskSnapshot
{
    public List<DiskInfo> Disks { get; init; } = [];
    public string TrimStatus { get; init; } = "—";
    public List<string> Warnings { get; init; } = [];
}
