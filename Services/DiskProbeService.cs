#nullable enable
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using DiskWatch.Models;

namespace DiskWatch.Services;

public sealed class DiskProbeService
{
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint IOCTL_STORAGE_PREDICT_FAILURE = 0x002D1404;
    private const uint IOCTL_STORAGE_PROTOCOL_COMMAND = 0x002D1480;
    private const uint IOCTL_ATA_PASS_THROUGH_DIRECT = 0x04D028;
    private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x04D014;

    private readonly PowerShellRunner _powerShell;

    public DiskProbeService() : this(new PowerShellRunner()) { }

    public DiskProbeService(PowerShellRunner powerShell)
    {
        _powerShell = powerShell;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROTOCOL_COMMAND
    {
        public uint Version;
        public uint Length;
        public uint ProtocolType;
        public uint Flags;
        public uint ProtocolDataRequestValue;
        public uint ProtocolDataRequestSubValue;
        public uint ProtocolDataOffset;
        public uint ProtocolDataLength;
        public uint FixedProtocolReturnData;
        public uint FixedProtocolReturnData2;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ATA_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public ushort AtaFlags;
        public byte TargetId;
        public byte Lun;
        public byte OperationCode;
        public byte Reserved1;
        public ushort DataTransferLength;
        public uint TimeOutValue;
        public uint Reserved2;
        public IntPtr DataBuffer;
        public byte PreviousTaskFile0;
        public byte PreviousTaskFile1;
        public byte PreviousTaskFile2;
        public byte PreviousTaskFile3;
        public byte PreviousTaskFile4;
        public byte PreviousTaskFile5;
        public byte PreviousTaskFile6;
        public byte PreviousTaskFile7;
        public byte CurrentTaskFile0;
        public byte CurrentTaskFile1;
        public byte CurrentTaskFile2;
        public byte CurrentTaskFile3;
        public byte CurrentTaskFile4;
        public byte CurrentTaskFile5;
        public byte CurrentTaskFile6;
        public byte CurrentTaskFile7;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SCSI_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public IntPtr DataBuffer;
        public uint SenseInfoOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Cdb;
    }

    public async Task<DiskSnapshot> ReadAsync(bool isRussian, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var diskList = new List<DiskInfo>();
            var warnings = new List<string>();
            var logPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log");

            // 0. PRIMARY SSD/HDD source: Get-PhysicalDisk + Get-StorageReliabilityCounter
            //   (gives Temperature, Wear, ReadErrorsTotal, WriteErrorsTotal, PowerOnHours
            //    reliably for NVMe/SATA/USB SSD -- the 3 SSD metrics that previously defaulted to '—')
            var physicalDiskMap = GetPhysicalDiskMapAsync(cancellationToken).GetAwaiter().GetResult();

            // 1. Map Logical Volumes (C:, D:) to Physical Disks
            var volumeMap = GetLogicalVolumeMap();

            // 2. Fetch StorageReliabilityCounters (Admin WMI MSFT_StorageReliabilityCounter)
            var reliabilityMap = GetStorageReliabilityMap();

            // TEMP DEBUG DUMP
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"=== RELIABILITY MAP DUMP {DateTime.Now:O} ===");
                sb.AppendLine($"Entries: {reliabilityMap.Count}");
                foreach (var kvp in reliabilityMap)
                {
                    sb.AppendLine($"Key={kvp.Key} | temp={kvp.Value.temp} | poh={kvp.Value.poh} | wear={kvp.Value.wear} | readErr={kvp.Value.readErr} | writeErr={kvp.Value.writeErr}");
                }
                System.IO.File.WriteAllText(logPath, sb.ToString());
            }
            catch { }

            // 3. Fetch ATA SMART Data (Admin WMI MSStorageDriver_FailurePredictData)
            var smartDataMap = GetSmartDataMap();

            // 4. Query Physical Disks via Win32_DiskDrive
            try
            {
                using var driveSearcher = new ManagementObjectSearcher(@"SELECT * FROM Win32_DiskDrive");
                foreach (ManagementObject drive in driveSearcher.Get())
                {
                    var pnpId = drive["PNPDeviceID"]?.ToString() ?? "";
                    var index = drive["Index"]?.ToString() ?? "";         // e.g. "0"
                    var deviceIdPath = drive["DeviceID"]?.ToString() ?? $@"\\.\PhysicalDrive{index}";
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

                    // Multi-Engine Hard Disk Sentinel / CrystalDiskInfo Hardware Pass-Through Probe
                    var hwResult = ProbeHardwareMultiEngine(deviceIdPath, index);

                    // If firmware is missing/unknown, try hardware pass-through firmware
                    if ((string.IsNullOrWhiteSpace(firmware) || firmware == "—") && !string.IsNullOrWhiteSpace(hwResult.firmware))
                    {
                        firmware = hwResult.firmware;
                    }

                    // Primary source record from Get-PhysicalDisk (matched by index or serial)
                    PhysicalDiskRecord? phys = null;
                    if (physicalDiskMap.TryGetValue(index, out var byIdx)) phys = byIdx;
                    else if (!string.IsNullOrWhiteSpace(serial) && serial != "—" && physicalDiskMap.TryGetValue(serial, out var bySer)) phys = bySer;

                    // Accurate NVMe / SSD / HDD Type Detection (Storage API BusType/MediaType first)
                    bool isNvme = phys?.BusType == 15 ||
                                  hwResult.isNvme ||
                                  model.Contains("NVME", StringComparison.OrdinalIgnoreCase) ||
                                  pnpId.Contains("NVME", StringComparison.OrdinalIgnoreCase) ||
                                  interfaceType.Contains("NVME", StringComparison.OrdinalIgnoreCase);

                    bool isUsb = phys?.BusType == 7 ||
                                 interfaceType.Contains("USB", StringComparison.OrdinalIgnoreCase) ||
                                 pnpId.Contains("USBSTOR", StringComparison.OrdinalIgnoreCase) ||
                                 model.Contains("USB", StringComparison.OrdinalIgnoreCase);

                    bool isSsd = isNvme ||
                                 phys?.MediaType == 4 ||
                                 mediaTypeRaw.Contains("SSD", StringComparison.OrdinalIgnoreCase) ||
                                 model.Contains("SSD", StringComparison.OrdinalIgnoreCase);

                    string typeBadge = isNvme ? "NVMe SSD" :
                        (isSsd ? (isUsb ? "USB SSD" : "SATA SSD") :
                        (isUsb ? "USB HDD" : "SATA HDD"));

                    // Volume mapping
                    var vols = new List<VolumeInfo>();
                    if (volumeMap.TryGetValue(pnpId, out var vList)) vols = vList;
                    else if (volumeMap.TryGetValue(index, out vList)) vols = vList;

                    // Reliability counters fallback
                    uint? relTemp = null;
                    ulong? relPoh = null;
                    byte? relWear = null;
                    ulong? relReadErr = null;
                    ulong? relWriteErr = null;

                    foreach (var kvp in reliabilityMap)
                    {
                        if (kvp.Key.Equals(index, StringComparison.OrdinalIgnoreCase) ||
                            (int.TryParse(kvp.Key, out var relIdx) && int.TryParse(index, out var drvIdx) && relIdx == drvIdx) ||
                            (!string.IsNullOrWhiteSpace(pnpId) && pnpId.IndexOf(kvp.Key, StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (!string.IsNullOrWhiteSpace(serial) && kvp.Key.IndexOf(serial, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            relTemp = kvp.Value.temp;
                            relPoh = kvp.Value.poh;
                            relWear = kvp.Value.wear;
                            relReadErr = kvp.Value.readErr;
                            relWriteErr = kvp.Value.writeErr;
                            break;
                        }
                    }

                    // Fallback reliability match by SerialNumber for NVMe/USB adapters
                    if (relReadErr == null && !string.IsNullOrWhiteSpace(serial) && serial != "—")
                    {
                        try
                        {
                            var searcher = new System.Management.ManagementObjectSearcher($"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE SerialNumber = '{serial.Replace("\\", "\\\\")}'");
                            foreach (System.Management.ManagementObject obj in searcher.Get())
                            {
                                var pnp = obj["PNPDeviceID"]?.ToString();
                                if (!string.IsNullOrEmpty(pnp))
                                {
                                    var match = reliabilityMap.FirstOrDefault(kvp => kvp.Key.IndexOf(pnp, StringComparison.OrdinalIgnoreCase) >= 0 || pnp.IndexOf(kvp.Key, StringComparison.OrdinalIgnoreCase) >= 0);
                                    if (match.Key != null)
                                    {
                                        var rel = match.Value;
                                        relTemp = rel.temp;
                                        relPoh = rel.poh;
                                        relWear = rel.wear;
                                        relReadErr = rel.readErr;
                                        relWriteErr = rel.writeErr;
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    // TEMP DEBUG PER-DRIVE MAP
                    try
                    {
                        var sb2 = new System.Text.StringBuilder();
                        sb2.AppendLine($"DRIVE {index} | Model={model} | Serial={serial} | PNP={pnpId}");
                        sb2.AppendLine($"  ReliabilityMatched: temp={relTemp} poh={relPoh} wear={relWear} readErr={relReadErr} writeErr={relWriteErr}");
                        System.IO.File.AppendAllText(logPath, sb2.ToString());
                    }
                    catch { }

                    // Strict PNPDeviceID Matching for ATA SMART Data
                    int? smartTemp = null;
                    int? smartPoh = null;
                    int? smartWear = null;
                    int healthLoss = 0;
                    ulong? smartReadErr = null;
                    ulong? smartWriteErr = null;

                    foreach (var kvp in smartDataMap)
                    {
                        if (!string.IsNullOrWhiteSpace(pnpId) &&
                            (kvp.Key.StartsWith(pnpId, StringComparison.OrdinalIgnoreCase) ||
                             pnpId.StartsWith(kvp.Key.TrimEnd('_', '0', '1', '2', '3'), StringComparison.OrdinalIgnoreCase)))
                        {
                            smartTemp = kvp.Value.temp;
                            smartPoh = kvp.Value.poh;
                            smartWear = kvp.Value.wear;
                            healthLoss = kvp.Value.healthLoss;
                            smartReadErr = kvp.Value.readErr;
                            smartWriteErr = kvp.Value.writeErr;
                            break;
                        }
                    }

                    // Resolve final Temperature & POH: pass-through -> Get-PhysicalDisk -> reliability counters -> SMART
                    int? temp = hwResult.temp
                        ?? (phys?.Temperature is uint pt && pt > 0 && pt < 120 ? (int?)pt : null)
                        ?? ((relTemp.HasValue && relTemp.Value > 0 && relTemp.Value < 120) ? (int)relTemp.Value : smartTemp);
                    long? poh = hwResult.poh
                        ?? (phys?.PowerOnHours is ulong pp && pp > 0 ? (long?)pp : null)
                        ?? ((relPoh.HasValue && relPoh.Value > 0) ? (long)relPoh.Value : smartPoh);

                    // Resolve honest Health Percentage
                    int healthPercent = 100;
                    int? wearPct = hwResult.wear
                        ?? (phys?.Wear is byte pw && pw <= 100 ? (int?)pw : null)
                        ?? (relWear.HasValue && relWear.Value <= 100 ? (int?)relWear.Value : null)
                        ?? (smartWear.HasValue && smartWear.Value <= 100 ? (int?)smartWear.Value : null);
                    if (wearPct.HasValue)
                    {
                        healthPercent = Math.Clamp(100 - wearPct.Value, 0, 100);
                    }

                    if (healthLoss > 0)
                    {
                        healthPercent = Math.Max(0, healthPercent - healthLoss);
                    }

                    // Storage API health status caps the percentage (0=Healthy, 1=Warning, 2=Unhealthy)
                    if (phys != null)
                    {
                        if (phys.HealthStatus == 2 || phys.HealthStatus == 5) healthPercent = Math.Min(healthPercent, 30);
                        else if (phys.HealthStatus == 1) healthPercent = Math.Min(healthPercent, 70);
                    }

                    if (string.Equals(status, "Degraded", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Pred Fail", StringComparison.OrdinalIgnoreCase))
                    {
                        healthPercent = Math.Min(healthPercent, 45);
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
                    ulong readErr = phys?.ReadErrorsTotal ?? relReadErr ?? smartReadErr ?? hwResult.errors ?? 0;
                    ulong writeErr = phys?.WriteErrorsTotal ?? relWriteErr ?? smartWriteErr ?? hwResult.errors ?? 0;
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

    private static (bool isNvme, int? temp, long? poh, int? wear, ulong? errors, string? firmware) ProbeHardwareMultiEngine(string deviceIdPath, string driveIndex)
    {
        var pathsToTry = new List<string>();
        if (!string.IsNullOrWhiteSpace(deviceIdPath)) pathsToTry.Add(deviceIdPath);
        pathsToTry.Add($@"\\.\PhysicalDrive{driveIndex}");
        pathsToTry.Add($@"\\?\PhysicalDrive{driveIndex}");

        foreach (var path in pathsToTry)
        {
            try
            {
                uint[] accessModes = new uint[] {
                    0x80000000 | 0x40000000, // GENERIC_READ | GENERIC_WRITE
                    0x80000000,             // GENERIC_READ
                    0x0080,                 // FILE_READ_ATTRIBUTES
                    0                       // Zero Access
                };

                foreach (var access in accessModes)
                {
                    var handle = CreateFile(
                        path,
                        access,
                        0x00000001 | 0x00000002 | 0x00000004,
                        IntPtr.Zero,
                        3,
                        0,
                        IntPtr.Zero);

                    if (handle.IsInvalid) continue;

                    using (handle)
                    {
                        // Engine 1: IOCTL_STORAGE_PROTOCOL_COMMAND (NVMe Admin Command Opcode 0x02)
                        var e1 = ProbeNvmeProtocolCommand(handle);
                        if (e1.temp.HasValue || e1.poh.HasValue || e1.wear.HasValue)
                        {
                            return (true, e1.temp, e1.poh, e1.wear, e1.errors, e1.firmware);
                        }

                        // Engine 2: IOCTL_STORAGE_QUERY_PROPERTY (PropertyId 49 & 50, offsets 12 & 8)
                        var e2 = ProbeNvmeQueryProperty(handle);
                        if (e2.temp.HasValue || e2.poh.HasValue || e2.wear.HasValue)
                        {
                            return (true, e2.temp, e2.poh, e2.wear, e2.errors, null);
                        }

                        // Engine 3: IOCTL_STORAGE_PREDICT_FAILURE (0x002D1404)
                        var e3 = ProbePredictFailure(handle);
                        if (e3.temp.HasValue || e3.poh.HasValue)
                        {
                            return (false, e3.temp, e3.poh, e3.wear, null, null);
                        }

                        // Engine 4: SCSI SAT Pass-Through 16 (Opcode 0x85 / 0xA1) for USB SSDs & SATA SSDs
                        var e4 = ProbeScsiSatPassThrough(handle);
                        if (e4.temp.HasValue || e4.poh.HasValue)
                        {
                            return (false, e4.temp, e4.poh, e4.wear, null, e4.firmware);
                        }

                        // Engine 5: IOCTL_ATA_PASS_THROUGH_DIRECT (ATA SMART Read Data 0xB0/0xD0)
                        var e5 = ProbeAtaPassThrough(handle);
                        if (e5.temp.HasValue || e5.poh.HasValue)
                        {
                            return (false, e5.temp, e5.poh, e5.wear, null, e5.firmware);
                        }
                    }
                }
            }
            catch { }
        }

        return (false, null, null, null, null, null);
    }

    private static (int? temp, long? poh, int? wear, ulong? errors, string? firmware) ProbeNvmeProtocolCommand(SafeFileHandle handle)
    {
        try
        {
            uint[] flagsToTest = new uint[] { 0x01, 0x02, 0x00 };
            foreach (uint flagVal in flagsToTest)
            {
                int cmdSize = Marshal.SizeOf(typeof(STORAGE_PROTOCOL_COMMAND));
                int bufferSize = cmdSize + 512;
                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                for (int i = 0; i < bufferSize; i++) Marshal.WriteByte(buffer, i, 0);

                STORAGE_PROTOCOL_COMMAND cmd = new STORAGE_PROTOCOL_COMMAND
                {
                    Version = 1,
                    Length = (uint)cmdSize,
                    ProtocolType = 7, // ProtocolTypeNvme
                    Flags = flagVal,  // STORAGE_PROTOCOL_COMMAND_FLAG_ADAPTER_DATA or DEVICE_DATA
                    ProtocolDataRequestValue = 0x02, // LogPage 0x02 (SMART)
                    ProtocolDataRequestSubValue = 0,
                    ProtocolDataOffset = (uint)cmdSize,
                    ProtocolDataLength = 512
                };

                Marshal.StructureToPtr(cmd, buffer, false);

                bool ok = DeviceIoControl(handle, IOCTL_STORAGE_PROTOCOL_COMMAND, buffer, (uint)bufferSize, buffer, (uint)bufferSize, out uint returned, IntPtr.Zero);
                if (ok && returned >= cmdSize + 100)
                {
                    byte[] outBytes = new byte[returned];
                    Marshal.Copy(buffer, outBytes, 0, (int)returned);

                    byte[] nvmeLog = new byte[512];
                    Array.Copy(outBytes, cmdSize, nvmeLog, 0, 512);

                    ushort compTempK = BitConverter.ToUInt16(nvmeLog, 1);
                    int? temp = null;
                    if (compTempK > 200 && compTempK < 400) temp = compTempK - 273;

                    byte pctUsed = nvmeLog[5];
                    int? wear = null;
                    if (pctUsed <= 100) wear = pctUsed;

                    ulong p = BitConverter.ToUInt64(nvmeLog, 128);
                    long? poh = null;
                    if (p > 0 && p < 10000000) poh = (long)p;

                    ulong err = BitConverter.ToUInt64(nvmeLog, 160);

                    Marshal.FreeHGlobal(buffer);

                    if (temp.HasValue || poh.HasValue || wear.HasValue)
                    {
                        return (temp, poh, wear, err, null);
                    }
                }

                Marshal.FreeHGlobal(buffer);
            }

            return (null, null, null, null, null);
        }
        catch
        {
            return (null, null, null, null, null);
        }
    }

    private static (int? temp, long? poh, int? wear, ulong? errors) ProbeNvmeQueryProperty(SafeFileHandle handle)
    {
        try
        {
            foreach (uint propertyId in new uint[] { 49, 50 })
            {
                foreach (int pDataOffset in new int[] { 12, 8 })
                {
                    foreach (int dataOffsetVal in new int[] { pDataOffset + 32, 44, 40, 36, 32 })
                    {
                        int querySize = pDataOffset + 32;
                        int outBufferSize = querySize + 512;

                        IntPtr inBuffer = Marshal.AllocHGlobal(querySize);
                        for (int i = 0; i < querySize; i++) Marshal.WriteByte(inBuffer, i, 0);

                        Marshal.WriteInt32(inBuffer, 0, (int)propertyId);
                        Marshal.WriteInt32(inBuffer, 4, 0);

                        IntPtr protocolDataPtr = IntPtr.Add(inBuffer, pDataOffset);
                        Marshal.WriteInt32(protocolDataPtr, 0, 7);              // ProtocolTypeNvme = 7
                        Marshal.WriteInt32(protocolDataPtr, 4, 1);              // NVMeDataTypeLogPage = 1
                        Marshal.WriteInt32(protocolDataPtr, 8, 2);              // LogPage 0x02
                        Marshal.WriteInt32(protocolDataPtr, 12, 0);             // SubValue = 0
                        Marshal.WriteInt32(protocolDataPtr, 16, dataOffsetVal); // Offset
                        Marshal.WriteInt32(protocolDataPtr, 20, 512);            // Length

                        IntPtr outBuffer = Marshal.AllocHGlobal(outBufferSize);

                        bool success = DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, inBuffer, (uint)querySize, outBuffer, (uint)outBufferSize, out uint bytesReturned, IntPtr.Zero);

                        if (success && bytesReturned >= 100)
                        {
                            byte[] outBytes = new byte[bytesReturned];
                            Marshal.Copy(outBuffer, outBytes, 0, (int)bytesReturned);

                            uint offset = BitConverter.ToUInt32(outBytes, pDataOffset + 16);
                            if (offset == 0 || offset >= bytesReturned) offset = (uint)querySize;

                            if (offset + 512 <= bytesReturned)
                            {
                                byte[] nvmeLog = new byte[512];
                                Array.Copy(outBytes, (int)offset, nvmeLog, 0, 512);

                                ushort compTempK = BitConverter.ToUInt16(nvmeLog, 1);
                                int? temp = null;
                                if (compTempK > 200 && compTempK < 400) temp = compTempK - 273;

                                byte pctUsed = nvmeLog[5];
                                int? wear = null;
                                if (pctUsed <= 100) wear = pctUsed;

                                ulong p = BitConverter.ToUInt64(nvmeLog, 128);
                                long? poh = null;
                                if (p > 0 && p < 10000000) poh = (long)p;

                                ulong err = BitConverter.ToUInt64(nvmeLog, 160);

                                Marshal.FreeHGlobal(inBuffer);
                                Marshal.FreeHGlobal(outBuffer);

                                if (temp.HasValue || poh.HasValue || wear.HasValue)
                                {
                                    return (temp, poh, wear, err);
                                }
                            }
                        }

                        Marshal.FreeHGlobal(inBuffer);
                        Marshal.FreeHGlobal(outBuffer);
                    }
                }
            }
            return (null, null, null, null);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private static (int? temp, long? poh, int? wear) ProbePredictFailure(SafeFileHandle handle)
    {
        try
        {
            int bufferSize = 516;
            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
            bool ok = DeviceIoControl(handle, IOCTL_STORAGE_PREDICT_FAILURE, IntPtr.Zero, 0, buffer, (uint)bufferSize, out uint returned, IntPtr.Zero);
            int? temp = null;
            long? poh = null;
            int? wear = null;

            if (ok && returned >= 512)
            {
                byte[] bytes = new byte[returned];
                Marshal.Copy(buffer, bytes, 0, (int)returned);

                for (int i = 4; i <= 350; i += 12)
                {
                    if (i + 12 > bytes.Length) break;
                    byte attrId = bytes[i];
                    if (attrId == 0) continue;
                    byte normValue = bytes[i + 3];
                    uint rawVal = BitConverter.ToUInt32(bytes, i + 5);

                    if (attrId == 9 && rawVal > 0 && rawVal < 1000000) poh = (long)rawVal;
                    if ((attrId == 194 || attrId == 190) && rawVal > 0 && rawVal < 120) temp = (int)(rawVal & 0xFF);
                    if (attrId == 231 || attrId == 233 || attrId == 177 || attrId == 169)
                    {
                        if (normValue > 0 && normValue <= 100) wear = 100 - normValue;
                    }
                }
            }

            Marshal.FreeHGlobal(buffer);
            return (temp, poh, wear);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static (int? temp, long? poh, int? wear, string? firmware) ProbeScsiSatPassThrough(SafeFileHandle handle)
    {
        try
        {
            int bufferSize = 512;
            IntPtr dataBuffer = Marshal.AllocHGlobal(bufferSize);
            for (int i = 0; i < bufferSize; i++) Marshal.WriteByte(dataBuffer, i, 0);

            byte[] cdb = new byte[16];
            cdb[0] = 0x85; // ATA PASS-THROUGH 16
            cdb[1] = 0x08; // PIO Data-In
            cdb[2] = 0x0E; // T_DIR=1, BSY=0
            cdb[3] = 0x00; // Features
            cdb[4] = 0x00; // Features
            cdb[5] = 0x01; // Sector count = 1
            cdb[6] = 0x00; // LBA Low
            cdb[7] = 0x00; // LBA Low
            cdb[8] = 0x4F; // LBA Mid (SMART Magic)
            cdb[9] = 0x00; // LBA Mid
            cdb[10] = 0xC2; // LBA High (SMART Magic)
            cdb[11] = 0x00; // LBA High
            cdb[12] = 0x00; // Device
            cdb[13] = 0xB0; // Command: SMART READ DATA

            SCSI_PASS_THROUGH_DIRECT spt = new SCSI_PASS_THROUGH_DIRECT
            {
                Length = (ushort)Marshal.SizeOf(typeof(SCSI_PASS_THROUGH_DIRECT)),
                CdbLength = 16,
                DataIn = 1,
                DataTransferLength = (uint)bufferSize,
                TimeOutValue = 5,
                DataBuffer = dataBuffer,
                Cdb = cdb
            };

            int sptSize = Marshal.SizeOf(typeof(SCSI_PASS_THROUGH_DIRECT));
            IntPtr sptPtr = Marshal.AllocHGlobal(sptSize);
            Marshal.StructureToPtr(spt, sptPtr, false);

            bool ok = DeviceIoControl(handle, IOCTL_SCSI_PASS_THROUGH_DIRECT, sptPtr, (uint)sptSize, sptPtr, (uint)sptSize, out uint returned, IntPtr.Zero);
            int? temp = null;
            long? poh = null;
            int? wear = null;

            if (ok)
            {
                byte[] bytes = new byte[512];
                Marshal.Copy(dataBuffer, bytes, 0, 512);

                for (int i = 2; i <= 350; i += 12)
                {
                    byte attrId = bytes[i];
                    if (attrId == 0) continue;
                    byte normValue = bytes[i + 3];
                    uint rawVal = BitConverter.ToUInt32(bytes, i + 5);

                    if (attrId == 9 && rawVal > 0 && rawVal < 1000000) poh = (long)rawVal;
                    if ((attrId == 194 || attrId == 190) && rawVal > 0 && rawVal < 120) temp = (int)(rawVal & 0xFF);
                    if (attrId == 231 || attrId == 233 || attrId == 177 || attrId == 169)
                    {
                        if (normValue > 0 && normValue <= 100) wear = 100 - normValue;
                    }
                }
            }

            Marshal.FreeHGlobal(dataBuffer);
            Marshal.FreeHGlobal(sptPtr);
            return (temp, poh, wear, null);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private static (int? temp, long? poh, int? wear, string? firmware) ProbeAtaPassThrough(SafeFileHandle handle)
    {
        try
        {
            IntPtr dataBuffer = Marshal.AllocHGlobal(512);
            for (int i = 0; i < 512; i++) Marshal.WriteByte(dataBuffer, i, 0);

            ATA_PASS_THROUGH_DIRECT ata = new ATA_PASS_THROUGH_DIRECT
            {
                Length = (ushort)Marshal.SizeOf(typeof(ATA_PASS_THROUGH_DIRECT)),
                AtaFlags = 0x02, // ATA_FLAGS_DATA_IN
                DataTransferLength = 512,
                TimeOutValue = 3,
                DataBuffer = dataBuffer,
                CurrentTaskFile0 = 0x00, // Features
                CurrentTaskFile1 = 0x01, // Sector Count
                CurrentTaskFile2 = 0x00, // LBA Low
                CurrentTaskFile3 = 0x4F, // LBA Mid (SMART Magic)
                CurrentTaskFile4 = 0xC2, // LBA High (SMART Magic)
                CurrentTaskFile5 = 0x00, // Device/Head
                CurrentTaskFile6 = 0xB0  // Command: SMART READ DATA
            };

            int ataSize = Marshal.SizeOf(typeof(ATA_PASS_THROUGH_DIRECT));
            IntPtr ataPtr = Marshal.AllocHGlobal(ataSize);
            Marshal.StructureToPtr(ata, ataPtr, false);

            bool ok = DeviceIoControl(handle, IOCTL_ATA_PASS_THROUGH_DIRECT, ataPtr, (uint)ataSize, ataPtr, (uint)ataSize, out uint returned, IntPtr.Zero);
            int? temp = null;
            long? poh = null;
            int? wear = null;

            if (ok)
            {
                byte[] bytes = new byte[512];
                Marshal.Copy(dataBuffer, bytes, 0, 512);

                for (int i = 2; i <= 350; i += 12)
                {
                    byte attrId = bytes[i];
                    if (attrId == 0) continue;
                    byte normValue = bytes[i + 3];
                    uint rawVal = BitConverter.ToUInt32(bytes, i + 5);

                    if (attrId == 9 && rawVal > 0 && rawVal < 1000000) poh = (long)rawVal;
                    if ((attrId == 194 || attrId == 190) && rawVal > 0 && rawVal < 120) temp = (int)(rawVal & 0xFF);
                    if (attrId == 231 || attrId == 233 || attrId == 177 || attrId == 169)
                    {
                        if (normValue > 0 && normValue <= 100) wear = 100 - normValue;
                    }
                }
            }

            Marshal.FreeHGlobal(dataBuffer);
            Marshal.FreeHGlobal(ataPtr);
            return (temp, poh, wear, null);
        }
        catch
        {
            return (null, null, null, null);
        }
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
                var pnpId = drive["PNPDeviceID"]?.ToString() ?? "";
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

                if (!string.IsNullOrWhiteSpace(pnpId)) map[pnpId] = vols;
                if (!string.IsNullOrWhiteSpace(driveIndex)) map[driveIndex] = vols;
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, (uint? temp, ulong? poh, byte? wear, ulong? readErr, ulong? writeErr)> GetStorageReliabilityMap()
    {
        var map = new Dictionary<string, (uint? temp, ulong? poh, byte? wear, ulong? readErr, ulong? writeErr)>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> physSerialMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            try
            {
                using var physSearcher = new ManagementObjectSearcher(@"root\microsoft\windows\storage", @"SELECT DeviceId, SerialNumber FROM MSFT_PhysicalDisk");
                foreach (ManagementObject pd in physSearcher.Get())
                {
                    var pid = (pd["DeviceId"]?.ToString() ?? "").Trim();
                    var serial = (pd["SerialNumber"]?.ToString() ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(pid) && !string.IsNullOrWhiteSpace(serial))
                    {
                        physSerialMap[pid] = serial;
                    }
                }
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"), $"PHYSICALDISK ERROR: {ex.Message}{Environment.NewLine}"); } catch {}
            }
            try
            {
                using var relSearcher = new ManagementObjectSearcher(@"root\microsoft\windows\storage", @"SELECT * FROM MSFT_StorageReliabilityCounter");
                var count = 0;
                foreach (ManagementObject rel in relSearcher.Get())
                {
                    count++;
                    var deviceId = (rel["DeviceId"]?.ToString() ?? "").Trim();
                    uint? temp = rel["Temperature"] != null ? Convert.ToUInt32(rel["Temperature"]) : null;
                    ulong? poh = rel["PowerOnHours"] != null ? Convert.ToUInt64(rel["PowerOnHours"]) : null;
                    byte? wear = rel["Wear"] != null ? Convert.ToByte(rel["Wear"]) : null;
                    ulong? rErr = rel["ReadErrorsTotal"] != null ? Convert.ToUInt64(rel["ReadErrorsTotal"]) : null;
                    ulong? wErr = rel["WriteErrorsTotal"] != null ? Convert.ToUInt64(rel["WriteErrorsTotal"]) : null;

                    if (!string.IsNullOrWhiteSpace(deviceId))
                    {
                        var entry = (temp, poh, wear, rErr, wErr);
                        map[deviceId] = entry;
                        if (physSerialMap.TryGetValue(deviceId, out var serial) && !string.IsNullOrWhiteSpace(serial))
                        {
                            map[serial] = entry;
                        }
                    }
                }
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"), $"RELIABILITY COUNTERS FOUND: {count}{Environment.NewLine}"); } catch {}
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"), $"RELIABILITY QUERY ERROR: {ex.Message}{Environment.NewLine}"); } catch {}
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, (int? temp, int? poh, int? wear, int healthLoss, ulong? readErr, ulong? writeErr)> GetSmartDataMap()
    {
        var map = new Dictionary<string, (int? temp, int? poh, int? wear, int healthLoss, ulong? readErr, ulong? writeErr)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var smartSearcher = new ManagementObjectSearcher(@"root\wmi", @"SELECT * FROM MSStorageDriver_FailurePredictData");
            foreach (ManagementObject smart in smartSearcher.Get())
            {
                var instanceName = smart["InstanceName"]?.ToString() ?? "";
                byte[] bytes = (byte[])smart["VendorSpecific"];
                if (bytes == null || bytes.Length < 362) continue;

                int? temp = null;
                int? poh = null;
                int? wear = null;
                int healthLoss = 0;
                ulong? readErr = null;
                ulong? writeErr = null;

                for (int i = 2; i <= 350; i += 12)
                {
                    byte attrId = bytes[i];
                    if (attrId == 0) continue;

                    byte normValue = bytes[i + 3];
                    uint rawVal = BitConverter.ToUInt32(bytes, i + 5);

                    if (attrId == 9 && rawVal > 0 && rawVal < 1000000)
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

                    if (attrId == 5 && normValue <= 100 && rawVal > 0)
                    {
                        healthLoss += Math.Min(50, (int)rawVal * 2);
                    }

                    if (attrId == 197 && normValue <= 100 && rawVal > 0)
                    {
                        healthLoss += Math.Min(30, (int)rawVal * 5);
                    }

                    if (attrId == 198 && normValue <= 100 && rawVal > 0)
                    {
                        healthLoss += Math.Min(30, (int)rawVal * 5);
                    }

                    if (attrId == 1 && rawVal > 0)
                    {
                        readErr = rawVal;
                    }

                    if (attrId == 5 && rawVal > 0)
                    {
                        writeErr = writeErr.HasValue ? writeErr.Value + rawVal : rawVal;
                    }
                }

                map[instanceName] = (temp, poh, wear, healthLoss, readErr, writeErr);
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
                        ? "TRIM активен (DisableDeleteNotify = 0)"
                        : "TRIM active (DisableDeleteNotify = 0)";
                }
                if (text.Contains("= 1"))
                {
                    return isRussian
                        ? "TRIM отключён (DisableDeleteNotify = 1)"
                        : "TRIM disabled (DisableDeleteNotify = 1)";
                }
            }
        }
        catch { }
        return isRussian ? "TRIM: не определен" : "TRIM: unavailable";
    }

    private static string FormatBytes(double bytes)
    {
        if (bytes <= 0) return "—";
        if (bytes >= 1_000_000_000_000) return $"{bytes / 1_000_000_000_000:0.00} TB";
        return $"{bytes / 1_000_000_000:0.0} GB";
    }

    // ---- Primary SSD/HDD source: Get-PhysicalDisk + Get-StorageReliabilityCounter ----
    // Replaces reliance on Win32_DiskDrive + raw IOCTL pass-through as the *primary* path.
    // Windows Storage Management API reliably gives: Temperature, Wear, ReadErrorsTotal,
    // WriteErrorsTotal, PowerOnHours -- exactly the three SSD metrics that were missing.
    // Works for NVMe, SATA SSD, USB SSD and HDD alike, without admin pass-through IOCTLs.

    public sealed class PhysicalDiskRecord
    {
        [JsonPropertyName("DeviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("FriendlyName")]
        public string? FriendlyName { get; set; }

        [JsonPropertyName("SerialNumber")]
        public string? SerialNumber { get; set; }

        [JsonPropertyName("MediaType")]
        public int MediaType { get; set; } // 3=HDD, 4=SSD, 5=SCM, 0/1=Unspecified/Hybrid

        [JsonPropertyName("BusType")]
        public int BusType { get; set; } // 0=Unknown,1=SCSI,2=ATAPI,3=ATA,4=1394,5=SSA,6=Fibre,7=USB,8=RAID,9=iSCSI,10=SAS,11=SA,12=SD,15=NVMe,17=MMC,18=Virtual,21=FileBackedVirtual

        [JsonPropertyName("HealthStatus")]
        public int HealthStatus { get; set; } // 0=Healthy,1=Warning,2=Unhealthy,3=Unknown,5=Failed

        [JsonPropertyName("OperationalStatus")]
        public int OperationalStatus { get; set; }

        [JsonPropertyName("Size")]
        public ulong Size { get; set; }

        [JsonPropertyName("SpindleSpeed")]
        public uint SpindleSpeed { get; set; }

        // Reliability counters joined in (mapped by DeviceId)
        [JsonPropertyName("__Temperature")]
        public uint? Temperature { get; set; }

        [JsonPropertyName("__Wear")]
        public byte? Wear { get; set; }

        [JsonPropertyName("__PowerOnHours")]
        public ulong? PowerOnHours { get; set; }

        [JsonPropertyName("__ReadErrorsTotal")]
        public ulong? ReadErrorsTotal { get; set; }

        [JsonPropertyName("__WriteErrorsTotal")]
        public ulong? WriteErrorsTotal { get; set; }

        [JsonPropertyName("__StartStopCycleCount")]
        public uint? StartStopCycleCount { get; set; }

        [JsonPropertyName("__LoadUnloadCycleCount")]
        public uint? LoadUnloadCycleCount { get; set; }
    }

    private async Task<Dictionary<string, PhysicalDiskRecord>> GetPhysicalDiskMapAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, PhysicalDiskRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // 1) Get-PhysicalDisk -> PhysicalDiskRecord[] as JSON
            var psScript = @"$ErrorActionPreference='SilentlyContinue';
$disks = Get-PhysicalDisk | ForEach-Object {
    [PSCustomObject]@{
        DeviceId        = [string]$_.DeviceId
        FriendlyName    = [string]$_.FriendlyName
        SerialNumber    = [string]$_.SerialNumber
        MediaType       = [int]$_.MediaType
        BusType         = [int]$_.BusType
        HealthStatus    = [int]$_.HealthStatus
        OperationalStatus = [int]($_.OperationalStatus | Select-Object -First 1)
        Size            = [uint64]$_.Size
        SpindleSpeed    = [uint32]$_.SpindleSpeed
    }
}
$disks | ConvertTo-Json -Compress -Depth 3";

            try
            {
                var json = await _powerShell.RunAsync(psScript, ct);
                if (!string.IsNullOrWhiteSpace(json.Output) && json.ExitCode == 0)
                {
                    ParsePhysicalDisksJson(json.Output, map);
                }
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"),
                    $"Get-PhysicalDisk FAILED: {ex.Message}{Environment.NewLine}"); } catch { }
            }

            // 2) Get-StorageReliabilityCounter, join into records by DeviceId
            var relScript = @"$ErrorActionPreference='SilentlyContinue';
$rels = Get-StorageReliabilityCounter | ForEach-Object {
    [PSCustomObject]@{
        DeviceId             = [string]$_.DeviceId
        Temperature           = [long]$_.Temperature
        Wear                  = [long]$_.Wear
        PowerOnHours          = [long]$_.PowerOnHours
        ReadErrorsTotal       = [long]$_.ReadErrorsTotal
        WriteErrorsTotal      = [long]$_.WriteErrorsTotal
        StartStopCycleCount   = [long]$_.StartStopCycleCount
        LoadUnloadCycleCount  = [long]$_.LoadUnloadCycleCount
    }
}
$rels | ConvertTo-Json -Compress -Depth 3";

            try
            {
                var relJson = await _powerShell.RunAsync(relScript, ct);
                if (!string.IsNullOrWhiteSpace(relJson.Output) && relJson.ExitCode == 0)
                {
                    ApplyReliabilityJson(relJson.Output, map);
                }
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"),
                    $"Get-StorageReliabilityCounter FAILED: {ex.Message}{Environment.NewLine}"); } catch { }
            }
        }
        catch { }
        return map;
    }

    private static void ParsePhysicalDisksJson(string json, Dictionary<string, PhysicalDiskRecord> map)
    {
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            List<PhysicalDiskRecord>? disks;
            var trimmed = json.Trim();
            if (trimmed.StartsWith("["))
            {
                disks = JsonSerializer.Deserialize<List<PhysicalDiskRecord>>(trimmed, options);
            }
            else
            {
                var single = JsonSerializer.Deserialize<PhysicalDiskRecord>(trimmed, options);
                disks = single != null ? new List<PhysicalDiskRecord> { single } : null;
            }

            if (disks == null) return;

            foreach (var d in disks)
            {
                if (d == null || string.IsNullOrWhiteSpace(d.DeviceId)) continue;
                map[d.DeviceId!] = d;
                if (!string.IsNullOrWhiteSpace(d.SerialNumber)) map[d.SerialNumber!] = d;
            }
        }
        catch (Exception ex)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"),
                $"ParsePhysicalDisksJson FAILED: {ex.Message} | JSON head={(json.Length > 200 ? json[..200] : json)}{Environment.NewLine}"); } catch { }
        }
    }

    private sealed class ReliabilityRecord
    {
        [JsonPropertyName("DeviceId")] public string? DeviceId { get; set; }
        [JsonPropertyName("Temperature")] public long Temperature { get; set; }
        [JsonPropertyName("Wear")] public long Wear { get; set; }
        [JsonPropertyName("PowerOnHours")] public long PowerOnHours { get; set; }
        [JsonPropertyName("ReadErrorsTotal")] public long ReadErrorsTotal { get; set; }
        [JsonPropertyName("WriteErrorsTotal")] public long WriteErrorsTotal { get; set; }
        [JsonPropertyName("StartStopCycleCount")] public long StartStopCycleCount { get; set; }
        [JsonPropertyName("LoadUnloadCycleCount")] public long LoadUnloadCycleCount { get; set; }
    }

    private static void ApplyReliabilityJson(string json, Dictionary<string, PhysicalDiskRecord> map)
    {
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            List<ReliabilityRecord>? rels;
            var trimmed = json.Trim();
            if (trimmed.StartsWith("["))
            {
                rels = JsonSerializer.Deserialize<List<ReliabilityRecord>>(trimmed, options);
            }
            else
            {
                var single = JsonSerializer.Deserialize<ReliabilityRecord>(trimmed, options);
                rels = single != null ? new List<ReliabilityRecord> { single } : null;
            }

            if (rels == null) return;

            foreach (var r in rels)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.DeviceId)) continue;
                if (map.TryGetValue(r.DeviceId!, out var rec))
                {
                    rec.Temperature = r.Temperature > 0 ? (uint)r.Temperature : null;
                    rec.Wear = (r.Wear >= 0 && r.Wear <= 100) ? (byte)r.Wear : null;
                    rec.PowerOnHours = r.PowerOnHours > 0 ? (ulong)r.PowerOnHours : null;
                    rec.ReadErrorsTotal = r.ReadErrorsTotal > 0 ? (ulong)r.ReadErrorsTotal : null;
                    rec.WriteErrorsTotal = r.WriteErrorsTotal > 0 ? (ulong)r.WriteErrorsTotal : null;
                    rec.StartStopCycleCount = r.StartStopCycleCount > 0 ? (uint)r.StartStopCycleCount : null;
                    rec.LoadUnloadCycleCount = r.LoadUnloadCycleCount > 0 ? (uint)r.LoadUnloadCycleCount : null;
                }
            }
        }
        catch (Exception ex)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reliability_debug.log"),
                $"ApplyReliabilityJson FAILED: {ex.Message} | JSON head={(json.Length > 200 ? json[..200] : json)}{Environment.NewLine}"); } catch { }
        }
    }
}
