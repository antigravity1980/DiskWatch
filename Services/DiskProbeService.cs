using System.Globalization;
using System.Text.Json;
using DiskWatch.Models;

namespace DiskWatch.Services;

public sealed class DiskProbeService
{
    private readonly PowerShellRunner _runner = new();

    public async Task<DiskSnapshot> ReadAsync(bool isRussian, CancellationToken cancellationToken)
    {
        const string script = """
$ErrorActionPreference = 'SilentlyContinue'
$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$result = [ordered]@{ disks=@(); trim=@(); warnings=@() }

$volMap = @{}
try {
    $disks = Get-Disk -ErrorAction SilentlyContinue
    foreach ($dk in $disks) {
        $diskNum = $dk.Number
        $vols = @()
        $parts = Get-Partition -DiskNumber $diskNum -ErrorAction SilentlyContinue
        foreach ($p in $parts) {
            if ($p.DriveLetter) {
                $v = Get-Volume -Partition $p -ErrorAction SilentlyContinue
                $letterStr = [string]($p.DriveLetter + ":")
                $labelStr = if ($v) { [string]$v.FileSystemLabel } else { "" }
                $sizeNum = if ($v) { [UInt64]$v.Size } else { [UInt64]$p.Size }
                $freeNum = if ($v) { [UInt64]$v.SizeRemaining } else { 0 }
                $vols += [ordered]@{
                    Letter = $letterStr
                    Label = $labelStr
                    Size = $sizeNum
                    Free = $freeNum
                }
            }
        }
        $volMap[$diskNum] = $vols
    }
} catch {}

try { $physDisks = @(Get-PhysicalDisk -ErrorAction SilentlyContinue) } catch { $physDisks = @() }

if ($physDisks.Count -eq 0) {
    try {
        $w32Disks = @(Get-CimInstance -ClassName Win32_DiskDrive -ErrorAction SilentlyContinue)
        foreach ($w in $w32Disks) {
            $num = $w.Index
            $result.disks += [ordered]@{
                DeviceId = [string]$num
                FriendlyName = [string]$w.Model
                SerialNumber = [string]$w.SerialNumber
                HealthStatus = [string]$w.Status
                OperationalStatus = [string]$w.Status
                MediaType = if ($w.MediaType -like '*SSD*' -or $w.Model -like '*SSD*' -or $w.Model -like '*NVMe*') { 'SSD' } else { 'HDD' }
                BusType = [string]$w.InterfaceType
                Size = [UInt64]$w.Size
                FirmwareVersion = [string]$w.FirmwareRevision
                Wear = $null
                Temperature = $null
                PowerOnHours = $null
                ReadErrorsTotal = $null
                WriteErrorsTotal = $null
                Volumes = if ($volMap.ContainsKey($num)) { $volMap[$num] } else { @() }
            }
        }
    } catch {}
} else {
    foreach ($d in $physDisks) {
        $r = $null
        try { $r = $d | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue } catch {}

        $temp = if ($r) { $r.Temperature } else { $null }
        $poh = if ($r) { $r.PowerOnHours } else { $null }
        $wear = if ($r) { $r.Wear } else { $null }
        $rErr = if ($r) { $r.ReadErrorsTotal } else { $null }
        $wErr = if ($r) { $r.WriteErrorsTotal } else { $null }

        if ($null -eq $temp -or $temp -eq 0 -or $null -eq $poh -or $poh -eq 0) {
            try {
                $smartList = @(Get-CimInstance -Namespace root\wmi -ClassName MSStorageDriver_FailurePredictData -ErrorAction SilentlyContinue)
                foreach ($smartData in $smartList) {
                    if ($smartData.InstanceName -like "*$($d.DeviceId)*" -or $smartData.InstanceName -like "*$($d.SerialNumber)*" -or $smartData.InstanceName -like "*$($d.FriendlyName)*") {
                        if ($smartData.VendorSpecific) {
                            $bytes = $smartData.VendorSpecific
                            for ($i=2; $i -lt $bytes.Length - 12; $i+=12) {
                                $attrId = $bytes[$i]
                                if ($attrId -eq 0) { continue }
                                if (($null -eq $temp -or $temp -eq 0) -and ($attrId -eq 194 -or $attrId -eq 190)) {
                                    $rawTemp = $bytes[$i+5]
                                    if ($rawTemp -gt 0 -and $rawTemp -lt 110) { $temp = $rawTemp }
                                }
                                if (($null -eq $poh -or $poh -eq 0) -and $attrId -eq 9) {
                                    $rawPoh = [BitConverter]::ToUInt32($bytes, $i+5)
                                    if ($rawPoh -gt 0) { $poh = $rawPoh }
                                }
                                if ($null -eq $wear -and ($attrId -eq 231 -or $attrId -eq 233 -or $attrId -eq 177)) {
                                    $rawWear = $bytes[$i+3]
                                    if ($rawWear -gt 0 -and $rawWear -le 100) { $wear = 100 - $rawWear }
                                }
                            }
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
            DeviceId = [string]$diskNum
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
            ReadErrorsTotal = $rErr
            WriteErrorsTotal = $wErr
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
            return new DiskSnapshot { Warnings = [isRussian ? "Опрос дисков не вернул данных." : "Hardware probe returned no data."] };
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var root = document.RootElement;
            var warnings = ReadStrings(root, "warnings").Distinct().ToList();
            var disks = root.TryGetProperty("disks", out var source) ? ToArray(source).Select(x => MapDisk(x, isRussian)).ToList() : [];
            return new DiskSnapshot { Disks = disks, TrimStatus = ParseTrim(ReadStrings(root, "trim"), isRussian), Warnings = warnings };
        }
        catch (JsonException ex) { return new DiskSnapshot { Warnings = [$"Ошибка парсинга SMART: {ex.Message}"] }; }
    }

    private static DiskInfo MapDisk(JsonElement d, bool isRussian)
    {
        var deviceId = Text(d, "DeviceId");
        var name = Text(d, "FriendlyName");
        var serial = Text(d, "SerialNumber");

        if (serial != "—" && serial.EndsWith(" Healthy", StringComparison.OrdinalIgnoreCase))
        {
            serial = serial[..^8].Trim();
        }

        var rawHealth = Text(d, "HealthStatus");
        var wear = Number(d, "Wear");

        int healthPercent = 100;
        string healthDisplay;
        string healthColor;

        if (wear.HasValue)
        {
            healthPercent = Math.Clamp(100 - (int)wear.Value, 0, 100);
        }
        else if (string.Equals(rawHealth, "Warning", StringComparison.OrdinalIgnoreCase))
        {
            healthPercent = 60;
        }
        else if (string.Equals(rawHealth, "Unhealthy", StringComparison.OrdinalIgnoreCase))
        {
            healthPercent = 20;
        }

        if (healthPercent >= 90)
        {
            healthDisplay = $"{healthPercent}%";
            healthColor = "#00E676"; // Green
        }
        else if (healthPercent >= 70)
        {
            healthDisplay = $"{healthPercent}%";
            healthColor = "#FF9100"; // Orange/Yellow
        }
        else
        {
            healthDisplay = $"{healthPercent}%";
            healthColor = "#FF1744"; // Red
        }

        var mediaType = Text(d, "MediaType");
        var busType = Text(d, "BusType");
        var typeBadge = $"{busType} {mediaType}".Trim();
        if (string.IsNullOrWhiteSpace(typeBadge) || typeBadge == "— · —") typeBadge = "Storage Drive";

        var tempVal = Number(d, "Temperature");
        int? tempInt = tempVal.HasValue && tempVal.Value > 0 && tempVal.Value < 120 ? (int)tempVal.Value : null;
        string tempDisplay = tempInt.HasValue ? $"{tempInt.Value} °C" : "—";
        string tempColor = tempInt.HasValue ? (tempInt.Value > 60 ? "#FF1744" : tempInt.Value > 45 ? "#FF9100" : "#00E676") : "#78909C";

        var pohVal = Number(d, "PowerOnHours");
        string pohDisplay;
        if (pohVal.HasValue && pohVal.Value > 0)
        {
            int hours = (int)pohVal.Value;
            int days = hours / 24;
            pohDisplay = days > 0
                ? (isRussian ? $"{hours:N0} ч (~{days:N0} дн.)" : $"{hours:N0} h (~{days:N0} d)")
                : (isRussian ? $"{hours:N0} ч" : $"{hours:N0} h");
        }
        else
        {
            pohDisplay = "—";
        }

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
            DeviceId = deviceId,
            Name = name,
            SerialNumber = serial,
            Status = isRussian ? (healthPercent >= 90 ? "Отличное" : healthPercent >= 70 ? "Хорошее" : "Предупреждение")
                               : (healthPercent >= 90 ? "Excellent" : healthPercent >= 70 ? "Good" : "Warning"),
            TypeBadge = typeBadge,
            Capacity = FormatBytes(Number(d, "Size")),
            HealthPercent = healthPercent,
            HealthDisplay = healthDisplay,
            HealthColor = healthColor,
            Temperature = tempDisplay,
            TemperatureValue = tempInt,
            TemperatureColor = tempColor,
            PowerOnHours = pohDisplay,
            Firmware = Text(d, "FirmwareVersion"),
            ErrorSummary = $"R: {FormatCount(Number(d, "ReadErrorsTotal"), "")} / W: {FormatCount(Number(d, "WriteErrorsTotal"), "")}",
            Volumes = vols
        };
    }

    private static IEnumerable<JsonElement> ToArray(JsonElement item) => item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [item];
    private static List<string> ReadStrings(JsonElement root, string name) => root.TryGetProperty(name, out var value) ? ToArray(value).Select(x => x.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : [];
    private static string Text(JsonElement value, string property) => value.TryGetProperty(property, out var x) && x.ValueKind is not JsonValueKind.Null ? x.ToString() : "—";
    private static double? Number(JsonElement value, string property) => value.TryGetProperty(property, out var x) && double.TryParse(x.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static string FormatBytes(double? value) => value is null || value == 0 ? "—" : value >= 1_000_000_000_000 ? $"{value / 1_000_000_000_000:0.00} TB" : $"{value / 1_000_000_000:0.0} GB";
    private static string FormatCount(double? value, string unit) => value is null ? "0" : $"{value:0} {unit}".Trim();
    private static string ParseTrim(List<string> lines, bool isRussian)
    {
        var text = string.Join(" ", lines);
        if (text.Contains("= 0"))
        {
            return isRussian
                ? "TRIM включён (активна автоматическая очистка и оптимизация SSD, DisableDeleteNotify = 0)"
                : "TRIM enabled (automatic SSD optimization active, DisableDeleteNotify = 0)";
        }
        if (text.Contains("= 1"))
        {
            return isRussian
                ? "TRIM отключён (оптимизация SSD выключена, DisableDeleteNotify = 1)"
                : "TRIM disabled (DisableDeleteNotify = 1)";
        }
        return isRussian ? "TRIM: статус недоступен" : "TRIM: status unavailable";
    }
}
