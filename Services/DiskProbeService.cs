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
$ErrorActionPreference = 'SilentlyContinue'
$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$result = [ordered]@{ disks=@(); trim=@(); warnings=@() }

try { $physDisks = @(Get-PhysicalDisk -ErrorAction SilentlyContinue) } catch { $physDisks = @() }

$volMap = @{}
try {
    $parts = Get-Partition -ErrorAction SilentlyContinue
    foreach ($p in $parts) {
        if ($p.DriveLetter) {
            $v = Get-Volume -Partition $p -ErrorAction SilentlyContinue
            if ($v) {
                $diskId = $p.DiskNumber
                if (-not $volMap.ContainsKey($diskId)) { $volMap[$diskId] = @() }
                $volMap[$diskId] += [ordered]@{
                    Letter = [string]($p.DriveLetter + ":")
                    Label = [string]$v.FileSystemLabel
                    Size = [UInt64]$v.Size
                    Free = [UInt64]$v.SizeRemaining
                }
            }
        }
    }
} catch {}

if ($physDisks.Count -eq 0) {
    try {
        $w32Disks = @(Get-CimInstance -ClassName Win32_DiskDrive -ErrorAction SilentlyContinue)
        foreach ($w in $w32Disks) {
            $result.disks += [ordered]@{
                DeviceId = $w.Index
                FriendlyName = [string]$w.Model
                SerialNumber = [string]$w.SerialNumber
                HealthStatus = [string]$w.Status
                OperationalStatus = [string]$w.Status
                MediaType = if ($w.MediaType -like '*SSD*' -or $w.Model -like '*SSD*') { 'SSD' } else { 'HDD' }
                BusType = [string]$w.InterfaceType
                Size = [UInt64]$w.Size
                FirmwareVersion = [string]$w.FirmwareRevision
                Wear = $null
                Temperature = $null
                PowerOnHours = $null
                ReadErrorsTotal = $null
                WriteErrorsTotal = $null
                Volumes = if ($volMap.ContainsKey($w.Index)) { $volMap[$w.Index] } else { @() }
            }
        }
    } catch {}
} else {
    foreach ($d in $physDisks) {
        $r = $null
        try { $r = $d | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue } catch {}

        $temp = $r.Temperature
        $poh = $r.PowerOnHours
        $wear = $r.Wear

        if ($null -eq $temp -or $temp -eq 0) {
            try {
                $smartData = Get-CimInstance -Namespace root\wmi -ClassName MSStorageDriver_FailurePredictData -ErrorAction SilentlyContinue |
                    Where-Object { $_.InstanceName -like "*$($d.DeviceId)*" -or $_.InstanceName -like "*$($d.SerialNumber)*" }
                if ($smartData -and $smartData.VendorSpecific) {
                    $bytes = $smartData.VendorSpecific
                    for ($i=0; $i -lt $bytes.Length - 12; $i+=12) {
                        $attrId = $bytes[$i]
                        if ($attrId -eq 194 -or $attrId -eq 190) {
                            $rawTemp = $bytes[$i+5]
                            if ($rawTemp -gt 0 -and $rawTemp -lt 100) { $temp = $rawTemp; break }
                        }
                        if ($attrId -eq 9) {
                            $rawPoh = [BitConverter]::ToUInt32($bytes, $i+5)
                            if ($rawPoh -gt 0) { $poh = $rawPoh }
                        }
                    }
                }
            } catch {}
        }

        $diskNum = [int]$d.DeviceId
        $diskVols = if ($volMap.ContainsKey($diskNum)) { $volMap[$diskNum] } else { @() }

        $cleanSerial = ([string]$d.SerialNumber).Trim()
        $cleanName = ([string]$d.FriendlyName).Trim()
        $cleanHealth = ([string]$d.HealthStatus).Trim()

        $result.disks += [ordered]@{
            DeviceId = $diskNum
            FriendlyName = $cleanName
            SerialNumber = $cleanSerial
            HealthStatus = $cleanHealth
            OperationalStatus = (@($d.OperationalStatus) -join ', ')
            MediaType = [string]$d.MediaType
            BusType = [string]$d.BusType
            Size = [UInt64]$d.Size
            FirmwareVersion = [string]$d.FirmwareVersion
            Wear = $wear
            Temperature = $temp
            PowerOnHours = $poh
            ReadErrorsTotal = $r.ReadErrorsTotal
            WriteErrorsTotal = $r.WriteErrorsTotal
            Volumes = $diskVols
        }
    }
}

try {
    $trimRes = fsutil behavior query DisableDeleteNotify 2>&1 | Out-String
    $result.trim = @($trimRes)
} catch {}

[pscustomobject]$result | ConvertTo-Json -Depth 6 -Compress
""";
        var result = await _runner.RunAsync(script, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Output))
            return new DiskSnapshot { Warnings = ["PowerShell hardware probe returned no data."] };
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            var warnings = ReadStrings(root, "warnings").Distinct().ToList();
            var disks = root.TryGetProperty("disks", out var source) ? ToArray(source).Select(MapDisk).ToList() : [];
            return new DiskSnapshot { Disks = disks, TrimStatus = ParseTrim(ReadStrings(root, "trim")), Warnings = warnings };
        }
        catch (JsonException ex) { return new DiskSnapshot { Warnings = [$"Hardware probe parse error: {ex.Message}"] }; }
    }

    private static DiskInfo MapDisk(JsonElement d)
    {
        var name = Text(d, "FriendlyName");
        var serial = Text(d, "SerialNumber");

        // Clean serial if it accidentally repeated the name or status
        if (serial != "—" && serial.EndsWith(" Healthy", StringComparison.OrdinalIgnoreCase))
        {
            serial = serial[..^8].Trim();
        }

        var rawHealth = Text(d, "HealthStatus");
        var wear = Number(d, "Wear");

        int? healthPercent = null;
        string healthDisplay;
        string healthColor;

        if (wear.HasValue)
        {
            healthPercent = Math.Clamp(100 - (int)wear.Value, 0, 100);
            if (rawHealth != "—" && !string.Equals(rawHealth, "Healthy", StringComparison.OrdinalIgnoreCase) && !string.Equals(rawHealth, "OK", StringComparison.OrdinalIgnoreCase))
            {
                healthDisplay = $"{rawHealth} ({healthPercent}%)";
                healthColor = "#FF1744"; // Red
            }
            else
            {
                healthDisplay = $"{healthPercent}%";
                healthColor = healthPercent >= 80 ? "#00E676" : healthPercent >= 50 ? "#FF9100" : "#FF1744";
            }
        }
        else
        {
            healthDisplay = rawHealth != "—" ? rawHealth : "OK";
            healthColor = string.Equals(healthDisplay, "Healthy", StringComparison.OrdinalIgnoreCase) || string.Equals(healthDisplay, "OK", StringComparison.OrdinalIgnoreCase)
                ? "#00E676" : "#FF9100";
        }

        var mediaType = Text(d, "MediaType");
        var busType = Text(d, "BusType");
        var typeBadge = $"{busType} {mediaType}".Trim();
        if (string.IsNullOrWhiteSpace(typeBadge) || typeBadge == "— · —") typeBadge = "Storage Drive";

        var tempVal = Number(d, "Temperature");
        int? tempInt = tempVal.HasValue && tempVal.Value > 0 && tempVal.Value < 120 ? (int)tempVal.Value : null;
        string tempDisplay = tempInt.HasValue ? $"{tempInt.Value} °C" : "—";
        string tempColor = tempInt.HasValue ? (tempInt.Value > 60 ? "#FF1744" : tempInt.Value > 45 ? "#FF9100" : "#00E676") : "#78909C";

        var vols = new List<VolumeInfo>();
        if (d.TryGetProperty("Volumes", out var volsElem) && volsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in volsElem.EnumerateArray())
            {
                var letter = Text(v, "Letter");
                var label = Text(v, "Label");
                var sz = Number(v, "Size");
                var free = Number(v, "Free");
                if (letter != "—")
                {
                    double pctFree = (sz.HasValue && sz.Value > 0 && free.HasValue) ? (free.Value / sz.Value) * 100.0 : 0;
                    vols.Add(new VolumeInfo
                    {
                        Letter = letter,
                        Label = label != "—" ? label : "",
                        TotalSize = FormatBytes(sz),
                        FreeSpace = FormatBytes(free),
                        FreePercentage = pctFree
                    });
                }
            }
        }

        return new DiskInfo
        {
            Name = name,
            SerialNumber = serial,
            Status = rawHealth,
            TypeBadge = typeBadge,
            Capacity = FormatBytes(Number(d, "Size")),
            HealthPercent = healthPercent,
            HealthDisplay = healthDisplay,
            HealthColor = healthColor,
            Temperature = tempDisplay,
            TemperatureValue = tempInt,
            TemperatureColor = tempColor,
            PowerOnHours = FormatCount(Number(d, "PowerOnHours"), "h"),
            Firmware = Text(d, "FirmwareVersion"),
            ErrorSummary = $"R: {FormatCount(Number(d, "ReadErrorsTotal"), "")} / W: {FormatCount(Number(d, "WriteErrorsTotal"), "")}".Replace("—", "0"),
            Volumes = vols
        };
    }

    private static IEnumerable<JsonElement> ToArray(JsonElement item) => item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [item];
    private static List<string> ReadStrings(JsonElement root, string name) => root.TryGetProperty(name, out var value) ? ToArray(value).Select(x => x.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : [];
    private static string Text(JsonElement value, string property) => value.TryGetProperty(property, out var x) && x.ValueKind is not JsonValueKind.Null ? x.ToString() : "—";
    private static double? Number(JsonElement value, string property) => value.TryGetProperty(property, out var x) && double.TryParse(x.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static string FormatBytes(double? value) => value is null || value == 0 ? "—" : value >= 1_000_000_000_000 ? $"{value / 1_000_000_000_000:0.00} TB" : $"{value / 1_000_000_000:0.0} GB";
    private static string FormatCount(double? value, string unit) => value is null ? "0" : $"{value:0} {unit}".Trim();
    private static string ParseTrim(List<string> lines)
    {
        var text = string.Join(" ", lines);
        if (text.Contains("= 0")) return "TRIM: enabled (DisableDeleteNotify = 0)";
        if (text.Contains("= 1")) return "TRIM: disabled (DisableDeleteNotify = 1)";
        return "TRIM: " + (string.IsNullOrWhiteSpace(text) ? "active" : text.Trim());
    }
}
