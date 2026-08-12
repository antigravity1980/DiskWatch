using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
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

            // 1. Map Logical Volumes (C:, D:) to Physical Disks
            var volumeMap = GetLogicalVolumeMap();

            // 2. Fetch StorageReliabilityCounters (Admin WMI MSFT_StorageReliabilityCounter)
            var reliabilityMap = GetStorageReliabilityMap();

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

                    // Accurate NVMe / SSD / HDD Type Detection
                    bool isNvme = model.Contains("NVME", StringComparison.OrdinalIgnoreCase) ||
                                  pnpId.Contains("NVME", StringComparison.OrdinalIgnoreCase) ||
                                  interfaceType.Contains("NVME", StringComparison.OrdinalIgnoreCase) ||
                                  hwResult.isNvme;

                    bool isUsb = interfaceType.Contains("USB", StringComparison.OrdinalIgnoreCase) ||
                                 pnpId.Contains("USBSTOR", StringComparison.OrdinalIgnoreCase) ||
                                 model.Contains("USB", StringComparison.OrdinalIgnoreCase);

                    bool isSsd = isNvme ||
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
                        if (kvp.Key == index || (!string.IsNullOrWhiteSpace(pnpId) && kvp.Key.StartsWith(pnpId, StringComparison.OrdinalIgnoreCase)))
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

                    // Resolve final Temperature & POH from 6 Pass-Through Engines
                    int? temp = hwResult.temp ?? ((relTemp.HasValue && relTemp.Value > 0 && relTemp.Value < 120) ? (int)relTemp.Value : smartTemp);
                    long? poh = hwResult.poh ?? ((relPoh.HasValue && relPoh.Value > 0) ? (long)relPoh.Value : smartPoh);

                    // Resolve honest Health Percentage
                    int healthPercent = 100;
                    if (hwResult.wear.HasValue && hwResult.wear.Value <= 100)
                    {
                        healthPercent = Math.Clamp(100 - hwResult.wear.Value, 0, 100);
                    }
                    else if (relWear.HasValue && relWear.Value <= 100)
                    {
                        healthPercent = Math.Clamp(100 - (int)relWear.Value, 0, 100);
                    }
                    else if (smartWear.HasValue && smartWear.Value <= 100)
                    {
                        healthPercent = Math.Clamp(100 - smartWear.Value, 0, 100);
                    }

                    if (healthLoss > 0)
                    {
                        healthPercent = Math.Max(0, healthPercent - healthLoss);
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
                    ulong readErr = relReadErr ?? smartReadErr ?? hwResult.errors ?? 0;
                    ulong writeErr = relWriteErr ?? smartWriteErr ?? hwResult.errors ?? 0;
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
}
