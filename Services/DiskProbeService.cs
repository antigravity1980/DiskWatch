using System.Globalization;
using System.IO;
using System.Management;
using DiskWatch.Models;

namespace DiskWatch.Services;

public sealed class DiskProbeService
{
    private readonly PowerShellRunner _runner = new();

    public async Task<DiskSnapshot> ReadAsync(bool isRussian, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var diskList = new List<DiskInfo>();
            var warnings = new List<string>();

            // 1. Map Logical Volumes (C:, D:) to Physical Disks
            var volumeMap = GetLogicalVolumeMap();

            // 2. Fetch StorageReliabilityCounters (Admin WMI MSFT_StorageReliabilityCounter)
            var reliabilityMap = GetStorageReliabilityMap();

            // 3. Fetch SMART Data (Admin WMI MSStorageDriver_FailurePredictData)
            var smartDataMap = GetSmartDataMap();

            // 4. Query Physical Disks via Win32_DiskDrive
            try
            {
                using var driveSearcher = new ManagementObjectSearcher(@"SELECT * FROM Win32_DiskDrive");
                foreach (ManagementObject drive in driveSearcher.Get())
                {
                    var deviceId = drive["DeviceID"]?.ToString() ?? "";   // e.g. "\\.\PHYSICALDRIVE0"
                    var index = drive["Index"]?.ToString() ?? "";         // e.g. "0"
                    var model = (drive["Model"]?.ToString() ?? "Storage Drive").Trim();
                    var serial = (drive["SerialNumber"]?.ToString() ?? "—").Trim();

                    // Clean serial string from glued status text
                    if (serial.EndsWith(" Healthy", StringComparison.OrdinalIgnoreCase))
                    {
                        serial = serial[..^8].Trim();
                    }

                    var interfaceType = drive["InterfaceType"]?.ToString() ?? "";
                    var mediaTypeRaw = drive["MediaType"]?.ToString() ?? "";
                    var firmware = (drive["FirmwareRevision"]?.ToString() ?? "—").Trim();
                    var status = drive["Status"]?.ToString() ?? "OK";
                    double sizeBytes = Convert.ToDouble(drive["Size"] ?? 0);

                    // Type Badge
                    string typeBadge = "SATA HDD";
                    if (interfaceType.Contains("NVMe", StringComparison.OrdinalIgnoreCase) || model.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
                    {
                        typeBadge = "NVMe SSD";
                    }
                    else if (mediaTypeRaw.Contains("SSD", StringComparison.OrdinalIgnoreCase) || model.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                    {
                        typeBadge = "SATA SSD";
                    }
                    else if (interfaceType.Contains("USB", StringComparison.OrdinalIgnoreCase))
                    {
                        typeBadge = "USB Drive";
                    }

                    // Volume mapping
                    var vols = new List<VolumeInfo>();
                    if (volumeMap.TryGetValue(deviceId, out var vList)) vols = vList;
                    else if (volumeMap.TryGetValue(index, out vList)) vols = vList;

                    // Reliability counters
                    uint? relTemp = null;
                    ulong? relPoh = null;
                    byte? relWear = null;
                    ulong? relReadErr = null;
                    ulong? relWriteErr = null;

                    foreach (var kvp in reliabilityMap)
                    {
                        if (kvp.Key == index || kvp.Key == deviceId || (!string.IsNullOrWhiteSpace(serial) && serial != "—" && kvp.Key.Contains(serial, StringComparison.OrdinalIgnoreCase)))
                        {
                            relTemp = kvp.Value.temp;
                            relPoh = kvp.Value.poh;
                            relWear = kvp.Value.wear;
                            relReadErr = kvp.Value.readErr;
                            relWriteErr = kvp.Value.writeErr;
                            break;
                        }
                    }

                    // SMART Vendor Data
                    int? smartTemp = null;
                    int? smartPoh = null;
                    int? smartWear = null;
                    int healthLoss = 0;

                    foreach (var kvp in smartDataMap)
                    {
                        if (kvp.Key.Contains(index, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrWhiteSpace(serial) && serial != "—" && kvp.Key.Contains(serial, StringComparison.OrdinalIgnoreCase)) ||
                            kvp.Key.Contains(model, StringComparison.OrdinalIgnoreCase))
                        {
                            smartTemp = kvp.Value.temp;
                            smartPoh = kvp.Value.poh;
                            smartWear = kvp.Value.wear;
                            healthLoss = kvp.Value.healthLoss;
                            break;
                        }
                    }

                    // Resolve final Temperature & POH
                    int? temp = (relTemp.HasValue && relTemp.Value > 0 && relTemp.Value < 120) ? (int)relTemp.Value : smartTemp;
                    long? poh = (relPoh.HasValue && relPoh.Value > 0) ? (long)relPoh.Value : smartPoh;

                    // Resolve honest Health Percentage
                    int healthPercent = 100;
                    if (relWear.HasValue && relWear.Value <= 100)
                    {
                        healthPercent = Math.Clamp(100 - (int)relWear.Value, 0, 100);
                    }
                    else if (smartWear.HasValue && smartWear.Value <= 100)
                    {
                        healthPercent = Math.Clamp(100 - smartWear.Value.Value, 0, 100);
                    }

                    if (healthLoss > 0)
                    {
                        healthPercent = Math.Max(0, healthPercent - healthLoss);
                    }

                    if (string.Equals(status, "Degraded", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Pred Fail", StringComparison.OrdinalIgnoreCase))
                    {
                        healthPercent = Math.Min(healthPercent, 45);
                    }
                    else if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
                    {
                        healthPercent = Math.Min(healthPercent, 65);
                    }

                    // Color coding
                    string healthColor = healthPercent >= 90 ? "#00E676" : healthPercent >= 70 ? "#FFD600" : "#FF1744";

                    // Format Power-On Hours
                    string pohDisplay;
                    if (poh.HasValue && poh.Value > 0)
                    {
                        long hours = poh.Value;
                        long days = hours / 24;
                        pohDisplay = days > 0
                            ? (isRussian ? $"{hours:N0} ч (~{days:N0} дн.)" : $"{hours:N0} h (~{days:N0} d)")
                            : (isRussian ? $"{hours:N0} ч" : $"{hours:N0} h");
                    }
                    else
                    {
                        pohDisplay = "—";
                    }

                    // Format Temperature
                    string tempDisplay = temp.HasValue ? $"{temp.Value} °C" : "—";
                    string tempColor = temp.HasValue ? (temp.Value > 55 ? "#FF1744" : temp.Value > 42 ? "#FFD600" : "#00E676") : "#78909C";

                    // Format Read/Write Errors
                    ulong readErr = relReadErr ?? 0;
                    ulong writeErr = relWriteErr ?? 0;
                    string errSummary = $"R: {readErr:N0} / W: {writeErr:N0}";

                    // Health status word
                    string statusWord = isRussian
                        ? (healthPercent >= 90 ? "Отличное" : healthPercent >= 70 ? "Хорошее" : healthPercent >= 50 ? "В норме" : "Предупреждение")
                        : (healthPercent >= 90 ? "Excellent" : healthPercent >= 70 ? "Good" : healthPercent >= 50 ? "Fair" : "Warning");

                    diskList.Add(new DiskInfo
                    {
                        DeviceId = index,
                        Name = model,
                        SerialNumber = serial,
                        Status = statusWord,
                        TypeBadge = typeBadge,
                        Capacity = FormatBytes(sizeBytes),
                        HealthPercent = healthPercent,
                        HealthDisplay = $"{healthPercent}%",
                        HealthColor = healthColor,
                        Temperature = tempDisplay,
                        TemperatureValue = temp,
                        TemperatureColor = tempColor,
                        PowerOnHours = pohDisplay,
                        Firmware = firmware,
                        ErrorSummary = errSummary,
                        Volumes = vols
                    });
                }
            }
            catch (Exception ex)
            {
                warnings.Add(isRussian ? $"Ошибка сбора WMI: {ex.Message}" : $"WMI probe error: {ex.Message}");
            }

            string trimText = QueryTrimStatus(isRussian);

            return new DiskSnapshot
            {
                Disks = diskList,
                TrimStatus = trimText,
                Warnings = warnings
            };
        }, cancellationToken);
    }

    private static Dictionary<string, List<VolumeInfo>> GetLogicalVolumeMap()
    {
        var map = new Dictionary<string, List<VolumeInfo>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var driveSearcher = new ManagementObjectSearcher(@"SELECT * FROM Win32_DiskDrive");
            foreach (ManagementObject drive in driveSearcher.Get())
            {
                var deviceId = drive["DeviceID"]?.ToString() ?? "";
                var driveIndex = drive["Index"]?.ToString() ?? "";
                var vols = new List<VolumeInfo>();

                string partQuery = $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{deviceId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition";
                using var partSearcher = new ManagementObjectSearcher(partQuery);
                foreach (ManagementObject partition in partSearcher.Get())
                {
                    var partDeviceId = partition["DeviceID"]?.ToString() ?? "";
                    string logQuery = $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partDeviceId}'}} WHERE AssocClass = Win32_LogicalDiskToPartition";
                    using var logSearcher = new ManagementObjectSearcher(logQuery);
                    foreach (ManagementObject logDisk in logSearcher.Get())
                    {
                        var letter = logDisk["DeviceID"]?.ToString() ?? "";
                        var label = logDisk["VolumeName"]?.ToString() ?? "";
                        double sz = Convert.ToDouble(logDisk["Size"] ?? 0);
                        double free = Convert.ToDouble(logDisk["FreeSpace"] ?? 0);

                        if (!string.IsNullOrWhiteSpace(letter))
                        {
                            double pctFree = sz > 0 ? (free / sz) * 100.0 : 0;
                            vols.Add(new VolumeInfo
                            {
                                Letter = letter,
                                Label = label,
                                TotalSize = FormatBytes(sz),
                                FreeSpace = FormatBytes(free),
                                FreePercentage = pctFree
                            });
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(deviceId)) map[deviceId] = vols;
                if (!string.IsNullOrWhiteSpace(driveIndex)) map[driveIndex] = vols;
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, (uint? temp, ulong? poh, byte? wear, ulong? readErr, ulong? writeErr)> GetStorageReliabilityMap()
    {
        var map = new Dictionary<string, (uint? temp, ulong? poh, byte? wear, ulong? readErr, ulong? writeErr)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var relSearcher = new ManagementObjectSearcher(@"root\microsoft\windows\storage", @"SELECT * FROM MSFT_StorageReliabilityCounter");
            foreach (ManagementObject rel in relSearcher.Get())
            {
                var deviceId = rel["DeviceId"]?.ToString() ?? "";
                uint? temp = rel["Temperature"] != null ? Convert.ToUInt32(rel["Temperature"]) : null;
                ulong? poh = rel["PowerOnHours"] != null ? Convert.ToUInt64(rel["PowerOnHours"]) : null;
                byte? wear = rel["Wear"] != null ? Convert.ToByte(rel["Wear"]) : null;
                ulong? rErr = rel["ReadErrorsTotal"] != null ? Convert.ToUInt64(rel["ReadErrorsTotal"]) : null;
                ulong? wErr = rel["WriteErrorsTotal"] != null ? Convert.ToUInt64(rel["WriteErrorsTotal"]) : null;

                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    map[deviceId] = (temp, poh, wear, rErr, wErr);
                }
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, (int? temp, int? poh, int? wear, int healthLoss)> GetSmartDataMap()
    {
        var map = new Dictionary<string, (int? temp, int? poh, int? wear, int healthLoss)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var smartSearcher = new ManagementObjectSearcher(@"root\wmi", @"SELECT * FROM MSStorageDriver_FailurePredictData");
            foreach (ManagementObject smart in smartSearcher.Get())
            {
                var instanceName = smart["InstanceName"]?.ToString() ?? "";
                byte[] bytes = (byte[])smart["VendorSpecific"];
                if (bytes == null || bytes.Length < 12) continue;

                int? temp = null;
                int? poh = null;
                int? wear = null;
                int healthLoss = 0;

                for (int i = 2; i < bytes.Length - 12; i += 12)
                {
                    byte attrId = bytes[i];
                    if (attrId == 0) continue;

                    byte normValue = bytes[i + 3];
                    uint rawVal = BitConverter.ToUInt32(bytes, i + 5);

                    if (attrId == 9 && rawVal > 0)
                    {
                        poh = (int)rawVal;
                    }

                    if ((attrId == 194 || attrId == 190) && rawVal > 0 && rawVal < 120)
                    {
                        temp = (int)(rawVal & 0xFF);
                        if (temp == 0 && normValue > 0 && normValue < 120) temp = normValue;
                    }

                    if (attrId == 231 || attrId == 233 || attrId == 177 || attrId == 169)
                    {
                        if (normValue > 0 && normValue <= 100) wear = 100 - normValue;
                    }

                    if (attrId == 5 && rawVal > 0)
                    {
                        healthLoss += Math.Min(50, (int)rawVal * 2);
                    }

                    if (attrId == 197 && rawVal > 0)
                    {
                        healthLoss += Math.Min(30, (int)rawVal * 5);
                    }

                    if (attrId == 198 && rawVal > 0)
                    {
                        healthLoss += Math.Min(30, (int)rawVal * 5);
                    }
                }

                map[instanceName] = (temp, poh, wear, healthLoss);
            }
        }
        catch { }
        return map;
    }

    private static string QueryTrimStatus(bool isRussian)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "fsutil",
                Arguments = "behavior query DisableDeleteNotify",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc != null)
            {
                string text = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                if (text.Contains("= 0"))
                {
                    return isRussian
                        ? "TRIM включён (автоматическая оптимизация SSD активна, DisableDeleteNotify = 0)"
                        : "TRIM enabled (automatic SSD optimization active, DisableDeleteNotify = 0)";
                }
                if (text.Contains("= 1"))
                {
                    return isRussian
                        ? "TRIM отключён (оптимизация SSD выключена, DisableDeleteNotify = 1)"
                        : "TRIM disabled (DisableDeleteNotify = 1)";
                }
            }
        }
        catch { }
        return isRussian ? "TRIM: статус не определен" : "TRIM: status unavailable";
    }

    private static string FormatBytes(double bytes)
    {
        if (bytes <= 0) return "—";
        if (bytes >= 1_000_000_000_000) return $"{bytes / 1_000_000_000_000:0.00} TB";
        return $"{bytes / 1_000_000_000:0.0} GB";
    }
}
