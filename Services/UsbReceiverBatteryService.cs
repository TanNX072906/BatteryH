using System.Runtime.InteropServices;
using System.Text;
using BatteryH.Models;
using Microsoft.Win32.SafeHandles;

namespace BatteryH.Services;

/// <summary>
/// Detects wireless peripherals connected via USB receivers (2.4GHz / Lightspeed / Unifying / Bolt)
/// and reads battery percentages natively via Win32 HID + Logitech HID++ 2.0.
/// Uses native overlapped ReadFile/WriteFile + CancelIoEx so it NEVER hangs or leaks handles.
/// </summary>
public sealed class UsbReceiverBatteryService
{
    private const ushort LogitechVid = 0x046D;
    private const ushort LogitechG435Pid = 0x0ADF;

    // HID++ 2.0 constants
    private const byte ReportIdShort = 0x10;
    private const byte ReportIdLong = 0x11;
    private const byte SwId = 0x0A;

    private const ushort FeatDeviceName = 0x0005;
    private const ushort FeatBatteryStatus = 0x1000;
    private const ushort FeatBatteryVoltage = 0x1001;
    private const ushort FeatUnifiedBattery = 0x1004;

    // Win32 constants
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const uint WAIT_OBJECT_0 = 0x00000000;

    // CfgMgr32 constants
    private const uint CR_SUCCESS = 0x00000000;
    private const uint CR_BUFFER_SMALL = 0x0000001A;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;

    private static readonly Guid HostContainerGuid = new("00000000-0000-0000-FFFF-FFFFFFFFFFFF");
    private static readonly DEVPROPKEY DEVPKEY_Device_ContainerId = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new(new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), 4);
    private static readonly DEVPROPKEY DEVPKEY_Device_Class = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 9);

    #region P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlappedEx
    {
        public IntPtr InternalLow;
        public IntPtr InternalHigh;
        public uint OffsetLow;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, [Out] char[] buffer, uint bufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(in Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, in Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, ref NativeOverlappedEx lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, [Out] byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, ref NativeOverlappedEx lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle hFile, ref NativeOverlappedEx lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle hFile, ref NativeOverlappedEx lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(uint dnDevInst, in DEVPROPKEY propertyKey, out uint propertyType, [Out] byte[]? propertyBuffer, ref uint propertyBufferSize, uint ulFlags);

    #endregion

    private sealed class HidppReading
    {
        public required string Key { get; init; }
        public required ushort Vid { get; init; }
        public required ushort Pid { get; init; }
        public required byte DeviceIndex { get; init; }
        public required string Name { get; init; }
        public int? BatteryPercent { get; set; }
        public bool IsConnected { get; set; }
        public bool IsCharging { get; set; }
    }

    private sealed class UsbContainerInfo
    {
        public Guid ContainerId { get; init; }
        public string? VidPid { get; set; }
        public ushort Vid { get; set; }
        public ushort Pid { get; set; }
        public string? Name { get; set; }
        public HashSet<string> Classes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public Task<List<BluetoothDeviceInfo>> QueryUsbReceiversAsync(AppSettings settings, CancellationToken ct = default)
    {
        return Task.Run(() => QueryUsbReceiversSync(settings, ct), ct);
    }

    private List<BluetoothDeviceInfo> QueryUsbReceiversSync(AppSettings settings, CancellationToken ct)
    {
        var usbContainers = ScanPresentUsbWirelessContainers();
        var hidppReadings = QueryLogitechHidppDevices(ct);
        var results = new List<BluetoothDeviceInfo>();
        var now = DateTime.Now;
        var matchedVidPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Add all Logitech HID++ devices that responded
        foreach (var reading in hidppReadings)
        {
            var vidPid = $"{reading.Vid:X4}:{reading.Pid:X4}";
            matchedVidPids.Add(vidPid);

            var matchingContainer = usbContainers.Values.FirstOrDefault(c =>
                string.Equals(c.VidPid, vidPid, StringComparison.OrdinalIgnoreCase));

            var category = ClassifyUsbDevice(reading.Name, matchingContainer?.Classes);
            var id = $"USB_{reading.Vid:X4}_{reading.Pid:X4}_{reading.DeviceIndex:X2}";
            var connLabel = reading.IsCharging ? "USB Receiver • Đang sạc" : "USB Receiver (HID++)";

            results.Add(new BluetoothDeviceInfo
            {
                Id = id,
                Name = reading.Name,
                Category = category,
                BatteryPercent = reading.BatteryPercent,
                IsConnected = reading.IsConnected,
                ConnectionType = connLabel,
                LastUpdated = now,
                ShowOnTaskbar = settings.ShouldShowOnTaskbar(id, category)
            });
        }

        // 2. Add other present wireless USB receivers (e.g. generic 2.4GHz dongles or powered-off Lightspeed receivers)
        foreach (var container in usbContainers.Values)
        {
            if (string.IsNullOrWhiteSpace(container.VidPid) || matchedVidPids.Contains(container.VidPid))
                continue;

            var name = container.Name ?? $"USB Receiver ({container.VidPid})";
            var category = ClassifyUsbDevice(name, container.Classes);
            var id = $"USB_{container.Vid:X4}_{container.Pid:X4}";

            results.Add(new BluetoothDeviceInfo
            {
                Id = id,
                Name = name,
                Category = category,
                BatteryPercent = null,
                IsConnected = true,
                ConnectionType = "USB 2.4GHz Receiver",
                LastUpdated = now,
                ShowOnTaskbar = settings.ShouldShowOnTaskbar(id, category)
            });
        }

        return results;
    }

    private List<HidppReading> QueryLogitechHidppDevices(CancellationToken ct)
    {
        var readings = new List<HidppReading>();
        var hidPaths = EnumerateHidDevicePaths();
        var queriedCollections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in hidPaths)
        {
            if (ct.IsCancellationRequested) break;
            if (!path.Contains("vid_046d", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                using var handle = CreateFileW(
                    path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero);

                if (handle.IsInvalid) continue;

                var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(handle, ref attrs) || attrs.VendorID != LogitechVid)
                    continue;

                if (!HidD_GetPreparsedData(handle, out var preparsed))
                    continue;

                HIDP_CAPS caps;
                try
                {
                    if (HidP_GetCaps(preparsed, out caps) <= 0)
                        continue;
                }
                finally
                {
                    HidD_FreePreparsedData(preparsed);
                }

                if (caps.UsagePage is not (0xFF00 or 0xFF43))
                    continue;

                if (caps.OutputReportByteLength < 7 || caps.InputReportByteLength < 7)
                    continue;

                var productName = GetProductString(handle) ?? $"Logitech ({attrs.ProductID:X4})";
                var collectionKey = $"{attrs.VendorID:X4}:{attrs.ProductID:X4}:{caps.UsagePage:X4}";
                if (!queriedCollections.Add(collectionKey))
                    continue;

                var outReportLen = (int)caps.OutputReportByteLength;
                var inReportLen = (int)caps.InputReportByteLength;

                // Special handling: Logitech G435 LIGHTSPEED (046D:0ADF, UsagePage 0xFF00, 65-byte CRC64 Holtek bridge)
                if (attrs.ProductID == LogitechG435Pid && caps.UsagePage == 0xFF00 && outReportLen == 65 && inReportLen == 65)
                {
                    var g435Reading = QueryLogitechG435Crc64(handle, attrs.VendorID, attrs.ProductID, productName);
                    if (g435Reading is not null)
                    {
                        readings.Add(g435Reading);
                    }
                    continue;
                }

                var reportId = outReportLen >= 20 ? ReportIdLong : ReportIdShort;

                // 1. Try direct device index 0xFF (Lightspeed headsets like G435, direct USB devices)
                var directReading = ProbeHidppDeviceIndex(handle, reportId, outReportLen, inReportLen, attrs.VendorID, attrs.ProductID, 0xFF, productName);
                if (directReading is not null)
                {
                    readings.Add(directReading);
                    continue;
                }

                // 2. Probe receiver slots 0x01..0x06 (Unifying / Bolt / Lightspeed multi-device receivers)
                for (byte slot = 1; slot <= 6; slot++)
                {
                    if (ct.IsCancellationRequested) break;
                    var slotReading = ProbeHidppDeviceIndex(handle, reportId, outReportLen, inReportLen, attrs.VendorID, attrs.ProductID, slot, productName);
                    if (slotReading is not null)
                    {
                        readings.Add(slotReading);
                    }
                }
            }
            catch
            {
                // Ignore busy or inaccessible HID collections
            }
        }

        return readings
            .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.BatteryPercent.HasValue).First())
            .ToList();
    }

    private static HidppReading? ProbeHidppDeviceIndex(
        SafeFileHandle handle,
        byte reportId,
        int outReportLen,
        int inReportLen,
        ushort vid,
        ushort pid,
        byte devIdx,
        string fallbackName)
    {
        // Fast probe: query Unified Battery (0x1004). If device doesn't respond at all, stop immediately!
        var unifiedIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatUnifiedBattery, out var responded);
        if (!responded)
            return null;

        int? batteryPercent = null;
        var isCharging = false;

        if (unifiedIdx > 0)
        {
            var resp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, unifiedIdx, functionId: 0x01);
            if (resp is { Length: >= 7 })
            {
                var soc = resp[4];
                if (soc <= 100) batteryPercent = soc;
                isCharging = resp[6] is 1 or 2 or 3;
            }
        }

        if (!batteryPercent.HasValue)
        {
            var statusIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatBatteryStatus, out _);
            if (statusIdx > 0)
            {
                var resp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, statusIdx, functionId: 0x00);
                if (resp is { Length: >= 7 })
                {
                    var level = resp[4];
                    if (level <= 100) batteryPercent = level;
                    isCharging = resp[6] is 1 or 2 or 3;
                }
            }
        }

        if (!batteryPercent.HasValue)
        {
            var voltIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatBatteryVoltage, out _);
            if (voltIdx > 0)
            {
                var resp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, voltIdx, functionId: 0x00);
                if (resp is { Length: >= 7 })
                {
                    var mv = (resp[4] << 8) | resp[5];
                    if (mv is >= 3000 and <= 4500) batteryPercent = EstimateLiPoPercent(mv);
                    isCharging = (resp[6] & 0x80) != 0;
                }
            }
        }

        var resolvedName = TryReadHidppDeviceName(handle, reportId, outReportLen, inReportLen, devIdx) ?? fallbackName;

        return new HidppReading
        {
            Key = $"{vid:X4}:{pid:X4}:{devIdx:X2}",
            Vid = vid,
            Pid = pid,
            DeviceIndex = devIdx,
            Name = resolvedName,
            BatteryPercent = batteryPercent,
            IsConnected = true,
            IsCharging = isCharging
        };
    }

    private static byte GetHidppFeatureIndex(
        SafeFileHandle handle,
        byte reportId,
        int outReportLen,
        int inReportLen,
        byte devIdx,
        ushort featureId,
        out bool deviceResponded)
    {
        deviceResponded = false;
        var resp = SendHidppCommand(
            handle,
            reportId,
            outReportLen,
            inReportLen,
            devIdx,
            featureIndex: 0x00,
            functionId: 0x00,
            param0: (byte)(featureId >> 8),
            param1: (byte)(featureId & 0xFF));

        if (resp is null || resp.Length < 5)
            return 0;

        if (resp[2] is 0xFF or 0x8F)
            return 0;

        deviceResponded = true;
        return resp[4];
    }

    private static string? TryReadHidppDeviceName(SafeFileHandle handle, byte reportId, int outReportLen, int inReportLen, byte devIdx)
    {
        var nameFeatIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatDeviceName, out _);
        if (nameFeatIdx == 0) return null;

        var countResp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, nameFeatIdx, functionId: 0x00);
        if (countResp is null || countResp.Length < 5) return null;

        var totalLen = Math.Min((int)countResp[4], 48);
        if (totalLen <= 0) return null;

        var bytes = new List<byte>(totalLen);
        var chunkSize = Math.Max(1, Math.Min(outReportLen, 20) - 4);

        for (var offset = 0; offset < totalLen; offset += chunkSize)
        {
            var chunkResp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, nameFeatIdx, functionId: 0x01, param0: (byte)offset);
            if (chunkResp is null || chunkResp.Length <= 4) break;

            var take = Math.Min(totalLen - offset, chunkResp.Length - 4);
            for (var i = 0; i < take; i++)
            {
                var b = chunkResp[4 + i];
                if (b == 0) break;
                bytes.Add(b);
            }
        }

        if (bytes.Count == 0) return null;
        var name = Encoding.UTF8.GetString(bytes.ToArray()).Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static byte[]? SendHidppCommand(
        SafeFileHandle handle,
        byte reportId,
        int outReportLen,
        int inReportLen,
        byte devIdx,
        byte featureIndex,
        byte functionId,
        byte param0 = 0,
        byte param1 = 0,
        byte param2 = 0)
    {
        var outBuf = new byte[outReportLen];
        outBuf[0] = reportId;
        outBuf[1] = devIdx;
        outBuf[2] = featureIndex;
        outBuf[3] = (byte)((functionId << 4) | (SwId & 0x0F));
        if (outReportLen > 4) outBuf[4] = param0;
        if (outReportLen > 5) outBuf[5] = param1;
        if (outReportLen > 6) outBuf[6] = param2;

        if (!WriteOverlapped(handle, outBuf, timeoutMs: 120))
            return null;

        var inBuf = new byte[inReportLen];
        var deadline = Environment.TickCount64 + 150;

        while (Environment.TickCount64 < deadline)
        {
            var remaining = (uint)Math.Max(15, deadline - Environment.TickCount64);
            var n = ReadOverlapped(handle, inBuf, remaining);
            if (n < 5) break;

            if (inBuf[1] != devIdx) continue;
            if (inBuf[2] is 0xFF or 0x8F) return inBuf[..n];
            if (inBuf[2] == featureIndex && (inBuf[3] & 0x0F) == SwId) return inBuf[..n];
        }

        return null;
    }

    private static bool WriteOverlapped(SafeFileHandle handle, byte[] buffer, uint timeoutMs)
    {
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlappedEx { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };

        var ok = WriteFile(handle, buffer, (uint)buffer.Length, out _, ref ov);
        if (ok) return true;

        var err = Marshal.GetLastWin32Error();
        if (err != ERROR_IO_PENDING) return false;

        if (WaitForSingleObject(ov.EventHandle, timeoutMs) == WAIT_OBJECT_0)
        {
            return GetOverlappedResult(handle, ref ov, out _, false);
        }

        CancelIoEx(handle, ref ov);
        GetOverlappedResult(handle, ref ov, out _, true);
        return false;
    }

    private static int ReadOverlapped(SafeFileHandle handle, byte[] buffer, uint timeoutMs)
    {
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlappedEx { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };

        var ok = ReadFile(handle, buffer, (uint)buffer.Length, out var bytesRead, ref ov);
        if (ok) return (int)bytesRead;

        var err = Marshal.GetLastWin32Error();
        if (err != ERROR_IO_PENDING) return 0;

        if (WaitForSingleObject(ov.EventHandle, timeoutMs) == WAIT_OBJECT_0)
        {
            return GetOverlappedResult(handle, ref ov, out bytesRead, false) ? (int)bytesRead : 0;
        }

        CancelIoEx(handle, ref ov);
        GetOverlappedResult(handle, ref ov, out _, true);
        return 0;
    }

    /// <summary>
    /// Reads battery voltage from Logitech G435 LIGHTSPEED (046D:0ADF) via its 65-byte CRC16/XMODEM
    /// Holtek USB bridge protocol, then cleanly restores bridge mode (0x85 0x02).
    /// </summary>
    private static HidppReading? QueryLogitechG435Crc64(SafeFileHandle handle, ushort vid, ushort pid, string productName)
    {
        byte[] enable = [1];
        byte[] disable = [2];
        byte[] init =
        [
            0x50, 0x41, 0x06, 0x01, 0x0D, 0x00, 0x25,
            0x34, 0x12, 0x5A, 0x5A, 0x01, 0, 0, 0, 0xF0, 0, 0, 0
        ];
        byte[] getMode = [0xE0];
        byte[] setMode = [0xE1, 1];
        byte[] batteryCmd = [0x00, 0x31];

        var sessionStarted = false;
        int millivolts = -1;

        try
        {
            sessionStarted = true;
            if (!G435Transact(handle, 0x84, enable, 50, -1, out _)) return null;
            if (!G435Transact(handle, 0x85, enable, 50, -1, out _)) return null;
            if (!G435Transact(handle, 0x80, init, 450, -1, out _)) return null;

            byte seq = 2;
            if (!G435SendPa(handle, 0x0E, 1, getMode, ref seq, 120, out _)) return null;
            if (!G435SendPa(handle, 0x0E, 2, setMode, ref seq, 120, out _)) return null;
            if (!G435SendPa(handle, 0x0E, 1, getMode, ref seq, 120, out _)) return null;
            if (!G435SendPa(handle, 0x06, 1, batteryCmd, ref seq, 1000, out millivolts)) return null;
        }
        finally
        {
            if (sessionStarted)
            {
                var closeFrame = G435MakeFrame(0x85, disable);
                WriteOverlapped(handle, closeFrame, timeoutMs: 120);
            }
        }

        if (millivolts < 2500 || millivolts > 4500)
            return null;

        return new HidppReading
        {
            Key = $"{vid:X4}:{pid:X4}:G435",
            Vid = vid,
            Pid = pid,
            DeviceIndex = 0xFF,
            Name = productName,
            BatteryPercent = EstimateLiPoPercent(millivolts),
            IsConnected = true,
            IsCharging = false
        };
    }

    private static bool G435SendPa(
        SafeFileHandle handle,
        byte category,
        byte lengthField,
        byte[] payload,
        ref byte sequence,
        uint waitMs,
        out int millivolts)
    {
        var currentSeq = sequence++;
        var body = new byte[5 + payload.Length];
        body[0] = 0x50; // 'P'
        body[1] = 0x41; // 'A'
        body[2] = category;
        body[3] = currentSeq;
        body[4] = lengthField;
        Array.Copy(payload, 0, body, 5, payload.Length);

        return G435Transact(handle, 0x80, body, waitMs, category == 0x06 ? currentSeq : -1, out millivolts);
    }

    private static bool G435Transact(
        SafeFileHandle handle,
        byte command,
        byte[] body,
        uint waitMs,
        int expectedBatterySeq,
        out int millivolts)
    {
        millivolts = -1;
        var frame = G435MakeFrame(command, body);
        if (!WriteOverlapped(handle, frame, timeoutMs: 150))
            return false;

        var inBuf = new byte[65];
        var deadline = Environment.TickCount64 + waitMs;

        while (Environment.TickCount64 < deadline)
        {
            var remaining = (uint)Math.Max(10, deadline - Environment.TickCount64);
            var n = ReadOverlapped(handle, inBuf, remaining);
            if (n <= 0) break;

            if (expectedBatterySeq >= 0)
            {
                var start = n == 65 ? 1 : 0;
                var mv = G435ParseBatteryForSequence(inBuf, start, n - start, expectedBatterySeq);
                if (mv >= 0)
                {
                    millivolts = mv;
                    return true;
                }
            }
        }

        return true;
    }

    private static byte[] G435MakeFrame(byte command, byte[] body)
    {
        var output = new byte[65];
        output[0] = 0x00; // Report ID 0
        output[1] = command;
        output[2] = (byte)body.Length;
        Array.Copy(body, 0, output, 5, Math.Min(body.Length, 60));

        var crc = Crc16Xmodem(output, 1, 64);
        output[3] = (byte)(crc & 0xFF);
        output[4] = (byte)(crc >> 8);
        return output;
    }

    private static ushort Crc16Xmodem(byte[] data, int offset, int length)
    {
        ushort crc = 0;
        for (var i = offset; i < offset + length; i++)
        {
            crc ^= (ushort)(data[i] << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        return crc;
    }

    private static int G435ParseBatteryForSequence(byte[] bytes, int startOffset, int length, int sequence)
    {
        for (var offset = startOffset; offset + 15 <= startOffset + length; offset++)
        {
            if (bytes[offset] != 0x50 || bytes[offset + 1] != 0x49) continue; // 'P','I'
            if (bytes[offset + 2] is not (1 or 6)) continue;

            var payloadLen = bytes[offset + 8] + (bytes[offset + 9] << 8);
            if (payloadLen < 5 || payloadLen > (startOffset + length) - offset - 10) continue;

            if (bytes[offset + 10] != 6 || (bytes[offset + 11] & 0x80) == 0 || bytes[offset + 12] != 0) continue;
            if (sequence >= 0 && (bytes[offset + 11] & 0x7F) != (sequence & 0x7F)) continue;

            var mv = bytes[offset + 13] | (bytes[offset + 14] << 8);
            if (mv is >= 2500 and <= 4500)
                return mv;
        }
        return -1;
    }

    private static int EstimateLiPoPercent(int millivolts) => millivolts switch
    {
        >= 4180 => 100,
        >= 4060 => 90,
        >= 3980 => 80,
        >= 3920 => 70,
        >= 3860 => 60,
        >= 3810 => 50,
        >= 3770 => 40,
        >= 3730 => 30,
        >= 3680 => 20,
        >= 3600 => 10,
        >= 3500 => 5,
        _ => 1
    };

    private static Dictionary<Guid, UsbContainerInfo> ScanPresentUsbWirelessContainers()
    {
        var ids = GetPresentDeviceInstanceIds();
        var byContainer = new Dictionary<Guid, UsbContainerInfo>();

        foreach (var instanceId in ids)
        {
            if (!instanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) &&
                !instanceId.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (CM_Locate_DevNodeW(out var devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                continue;

            var cid = GetGuidProperty(devInst, DEVPKEY_Device_ContainerId);
            if (!cid.HasValue || cid.Value == Guid.Empty || cid.Value == HostContainerGuid)
                continue;

            if (!byContainer.TryGetValue(cid.Value, out var info))
            {
                info = new UsbContainerInfo { ContainerId = cid.Value };
                byContainer[cid.Value] = info;
            }

            if (info.VidPid is null && TryParseVidPid(instanceId, out var vid, out var pid))
            {
                info.Vid = vid;
                info.Pid = pid;
                info.VidPid = $"{vid:X4}:{pid:X4}";
            }

            var devClass = GetStringProperty(devInst, DEVPKEY_Device_Class);
            if (!string.IsNullOrWhiteSpace(devClass))
            {
                info.Classes.Add(devClass.Trim());
            }

            var busDesc = GetStringProperty(devInst, DEVPKEY_Device_BusReportedDeviceDesc);
            if (!string.IsNullOrWhiteSpace(busDesc) && info.Name is null)
            {
                info.Name = busDesc.Trim();
            }
            else if (info.Name is null)
            {
                var friendly = GetStringProperty(devInst, DEVPKEY_Device_FriendlyName);
                if (!string.IsNullOrWhiteSpace(friendly) &&
                    !friendly.StartsWith("USB ", StringComparison.OrdinalIgnoreCase) &&
                    !friendly.StartsWith("HID", StringComparison.OrdinalIgnoreCase))
                {
                    info.Name = friendly.Trim();
                }
            }
        }

        var wireless = new Dictionary<Guid, UsbContainerInfo>();
        foreach (var kvp in byContainer)
        {
            var info = kvp.Value;
            if (string.IsNullOrWhiteSpace(info.Name)) continue;
            if (LooksLikeWirelessReceiver(info.Name))
            {
                wireless[kvp.Key] = info;
            }
        }

        return wireless;
    }

    private static bool LooksLikeWirelessReceiver(string name)
    {
        var lower = name.ToLowerInvariant();
        string[] keywords =
        [
            "wireless", "receiver", "dongle", "2.4g", "2.4 ghz",
            "lightspeed", "unifying", "logi bolt", "hyperspeed", "slipstream"
        ];
        foreach (var k in keywords)
        {
            if (lower.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static DeviceCategory ClassifyUsbDevice(string name, HashSet<string>? classes)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("headset") || lower.Contains("headphone") || lower.Contains("earbud") || lower.Contains("g435") || lower.Contains("g733") || lower.Contains("g535"))
            return DeviceCategory.Headphones;
        if (lower.Contains("mouse") || lower.Contains("g pro") || lower.Contains("g304") || lower.Contains("g305") || lower.Contains("g502") || lower.Contains("mx master") || lower.Contains("viper") || lower.Contains("deathadder"))
            return DeviceCategory.Mouse;
        if (lower.Contains("keyboard") || lower.Contains("mx keys") || lower.Contains("keychron"))
            return DeviceCategory.Keyboard;
        if (lower.Contains("controller") || lower.Contains("gamepad") || lower.Contains("xbox"))
            return DeviceCategory.Gamepad;

        if (classes is not null)
        {
            if (classes.Contains("MEDIA") || classes.Contains("AudioEndpoint")) return DeviceCategory.Headphones;
            if (classes.Contains("Mouse") && !classes.Contains("Keyboard")) return DeviceCategory.Mouse;
            if (classes.Contains("Keyboard") && !classes.Contains("Mouse")) return DeviceCategory.Keyboard;
            if (classes.Contains("Mouse")) return DeviceCategory.Mouse;
        }

        return DeviceCategory.Other;
    }

    private static bool TryParseVidPid(string instanceId, out ushort vid, out ushort pid)
    {
        vid = 0;
        pid = 0;
        var vidIdx = instanceId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        var pidIdx = instanceId.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (vidIdx < 0 || pidIdx < 0 || vidIdx + 8 > instanceId.Length || pidIdx + 8 > instanceId.Length)
            return false;

        return ushort.TryParse(instanceId.AsSpan(vidIdx + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out vid)
               && ushort.TryParse(instanceId.AsSpan(pidIdx + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out pid);
    }

    private static List<string> EnumerateHidDevicePaths()
    {
        var paths = new List<string>();
        HidD_GetHidGuid(out var hidGuid);

        var devInfo = SetupDiGetClassDevsW(in hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return paths;

        try
        {
            uint index = 0;
            var ifaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, in hidGuid, index++, ref ifaceData))
            {
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);
                if (requiredSize == 0) continue;

                var detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, detailBuf, requiredSize, out _, IntPtr.Zero))
                    {
                        var pathPtr = IntPtr.Add(detailBuf, 4);
                        var path = Marshal.PtrToStringUni(pathPtr);
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            paths.Add(path);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return paths;
    }

    private static string? GetProductString(SafeFileHandle handle)
    {
        var buf = new char[128];
        if (!HidD_GetProductString(handle, buf, (uint)(buf.Length * 2)))
            return null;

        var str = new string(buf).TrimEnd('\0').Trim();
        return string.IsNullOrWhiteSpace(str) ? null : str;
    }

    private static List<string> GetPresentDeviceInstanceIds()
    {
        var result = new List<string>();
        if (CM_Get_Device_ID_List_SizeW(out var len, null, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS || len == 0)
            return result;

        var buffer = new char[len];
        if (CM_Get_Device_ID_ListW(null, buffer, len, CM_GETIDLIST_FILTER_PRESENT) != CR_SUCCESS)
            return result;

        var start = 0;
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] == '\0')
            {
                if (i > start) result.Add(new string(buffer, start, i - start));
                else break;
                start = i + 1;
            }
        }
        return result;
    }

    private static byte[]? GetRawProperty(uint devInst, in DEVPROPKEY key)
    {
        uint size = 0;
        var res = CM_Get_DevNode_PropertyW(devInst, in key, out _, null, ref size, 0);
        if (res != CR_BUFFER_SMALL || size == 0) return null;

        var buffer = new byte[size];
        res = CM_Get_DevNode_PropertyW(devInst, in key, out _, buffer, ref size, 0);
        return res == CR_SUCCESS ? buffer : null;
    }

    private static Guid? GetGuidProperty(uint devInst, in DEVPROPKEY key)
    {
        var data = GetRawProperty(devInst, in key);
        return data is { Length: >= 16 } ? new Guid(data.AsSpan(0, 16)) : null;
    }

    private static string? GetStringProperty(uint devInst, in DEVPROPKEY key)
    {
        var data = GetRawProperty(devInst, in key);
        if (data is null || data.Length < 2) return null;
        var str = Encoding.Unicode.GetString(data).TrimEnd('\0');
        return string.IsNullOrWhiteSpace(str) ? null : str;
    }
}
