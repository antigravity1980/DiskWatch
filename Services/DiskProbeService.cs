using System.Globalization;
using System.Text.Json;
using DiskWatch.Models;

namespace DiskWatch.Services;

public sealed class DiskProbeService
{
    private readonly PowerShellRunner _runner = new();

    public async Task<DiskSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        const string script = """
$ErrorActionPreference = 'Continue'
$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$result = [ordered]@{ disks=@(); trim=@(); warnings=@() }
try {
  $physical = @(Get-PhysicalDisk -ErrorAction Stop)
  foreach ($d in $physical) {
    $r = $null
    try { $r = $d | Get-StorageReliabilityCounter -ErrorAction Stop } catch { $result.warnings += $_.Exception.Message }
    $result.disks += [ordered]@{
      FriendlyName=[string]$d.FriendlyName; SerialNumber=[string]$d.SerialNumber; HealthStatus=[string]$d.HealthStatus
      OperationalStatus=(@($d.OperationalStatus) -join ', '); MediaType=[string]$d.MediaType; BusType=[string]$d.BusType
      Size=[UInt64]$d.Size; FirmwareVersion=[string]$d.FirmwareVersion; Wear=$r.Wear; Temperature=$r.Temperature
      PowerOnHours=$r.PowerOnHours; PowerCycleCount=$r.PowerCycleCount; StartStopCount=$r.StartStopCount
      ReadErrorsTotal=$r.ReadErrorsTotal; WriteErrorsTotal=$r.WriteErrorsTotal; ReadLatencyMax=$r.ReadLatencyMax; WriteLatencyMax=$r.WriteLatencyMax
    }
  }
} catch { $result.warnings += ('Storage module: ' + $_.Exception.Message) }
try { $result.trim = @(fsutil behavior query DisableDeleteNotify 2>&1 | Out-String) } catch { $result.warnings += ('TRIM: ' + $_.Exception.Message) }
[pscustomobject]$result | ConvertTo-Json -Depth 5 -Compress
""";
        var result = await _runner.RunAsync(script, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Output))
            return new DiskSnapshot { Warnings = [$"PowerShell exit code {result.ExitCode}: {result.Error.Trim()}"] };
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            var warnings = ReadStrings(root, "warnings").Distinct().ToList();
            if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(result.Error)) warnings.Add(result.Error.Trim());
            var disks = root.TryGetProperty("disks", out var source) ? ToArray(source).Select(MapDisk).ToList() : [];
            return new DiskSnapshot { Disks = disks, TrimStatus = ParseTrim(ReadStrings(root, "trim")), Warnings = warnings };
        }
        catch (JsonException ex) { return new DiskSnapshot { Warnings = [$"Unexpected system response: {ex.Message}"] }; }
    }

    private static DiskInfo MapDisk(JsonElement d)
    {
        var wear = Number(d, "Wear");
        var health = Text(d, "HealthStatus");
        string healthDisplay;
        if (wear.HasValue)
        {
            var rem = $"{Math.Clamp(100 - wear.Value, 0, 100):0}%";
            healthDisplay = health != "—" && !string.Equals(health, "Healthy", StringComparison.OrdinalIgnoreCase)
                ? $"{health} ({rem})"
                : rem;
        }
        else
        {
            healthDisplay = health;
        }

        return new DiskInfo
        {
            Name = JoinNonEmpty(Text(d, "FriendlyName"), Text(d, "SerialNumber")), Status = JoinNonEmpty(health, Text(d, "OperationalStatus")),
            Type = JoinNonEmpty(Text(d, "MediaType"), Text(d, "BusType")), Capacity = FormatBytes(Number(d, "Size")), HealthDisplay = healthDisplay,
            Temperature = Number(d, "Temperature") is double temp && temp > 0 ? $"{temp:0} °C" : "—",
            PowerOnHours = FormatCount(Number(d, "PowerOnHours"), "h"), Firmware = Text(d, "FirmwareVersion"),
            ErrorSummary = $"R: {FormatCount(Number(d, "ReadErrorsTotal"), "")} / W: {FormatCount(Number(d, "WriteErrorsTotal"), "")}".Replace("—", "n/a")
        };
    }

    private static IEnumerable<JsonElement> ToArray(JsonElement item) => item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [item];
    private static List<string> ReadStrings(JsonElement root, string name) => root.TryGetProperty(name, out var value) ? ToArray(value).Select(x => x.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : [];
    private static string Text(JsonElement value, string property) => value.TryGetProperty(property, out var x) && x.ValueKind is not JsonValueKind.Null ? x.ToString() : "—";
    private static double? Number(JsonElement value, string property) => value.TryGetProperty(property, out var x) && double.TryParse(x.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static string JoinNonEmpty(params string[] values) => string.Join(" · ", values.Where(x => x != "—" && !string.IsNullOrWhiteSpace(x)));
    private static string FormatBytes(double? value) => value is null ? "—" : value >= 1_000_000_000_000 ? $"{value / 1_000_000_000_000:0.00} TB" : $"{value / 1_000_000_000:0.0} GB";
    private static string FormatCount(double? value, string unit) => value is null ? "—" : $"{value:0} {unit}".Trim();
    private static string ParseTrim(List<string> lines)
    {
        var text = string.Join(" ", lines);
        if (text.Contains("= 0")) return "TRIM: enabled (DisableDeleteNotify = 0)";
        if (text.Contains("= 1")) return "TRIM: disabled (DisableDeleteNotify = 1)";
        return "TRIM: " + (string.IsNullOrWhiteSpace(text) ? "unavailable" : text.Trim());
    }
}
