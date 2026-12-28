using System.Runtime.InteropServices;
using System.Text;
using BatteryH.Models;
using Microsoft.Win32.SafeHandles;

namespace BatteryH.Services;

/// <summary>
/// Multi-vendor USB wireless receiver &amp; peripheral battery service.
/// Supports:
/// - Logitech HID++ 2.0 (Unifying, Logi Bolt, Lightspeed) + Logitech G435 LIGHTSPEED (046D:0ADF)
/// - CompX / CX52850 / ATK / VXE / MCHOSE / Attack Shark / Zaopin / Darmoshark / Dareu / E-Dra / Ajazz / Delux
/// - Razer Wireless (0x1532) via 90-byte HID Feature Report (Class 0x07, Cmd 0x80/0x84)
/// - SteelSeries Wireless (0x1038) — Arctis / Nova
/// - HyperX Wireless (0x0951 / 0x03F0) — Cloud II / Flight
/// - Sony DualSense / DualShock 4 (0x054C)
/// - Generic 2.4GHz USB receiver discovery
/// All HID I/O uses native overlapped Win32 calls + CancelIoEx so it never hangs or leaks handles.
/// </summary>
public sealed class UsbReceiverBatteryService
{
    private const ushort VidLogitech = 0x046D;
    private const ushort PidLogitechG435 = 0x0ADF;
    private const ushort VidRazer = 0x1532;
    private const ushort VidSteelSeries = 0x1038;
    private const ushort VidHyperX1 = 0x0951;
    private const ushort VidHyperX2 = 0x03F0;
    private const ushort VidSony = 0x054C;
    private const ushort VidGameSir = 0x3537;
    private const ushort VidOnMicro = 0x32C2;
    private const ushort VidFlydigiLegacy = 0x04B4;
    private const ushort VidFlydigiNew = 0x37D7;

    // Common VIDs used by CompX / CX52850 / Beken / Nordic Chinese wireless mice & receivers
    // (VXE, ATK, VGN, MCHOSE, Attack Shark, Zaopin, Darmoshark, Dareu, E-Dra, Ajazz, Delux, Kysona)
    private static readonly HashSet<ushort> CompXCompatibleVids =
    [
        0x3554, // CompX (VXE, ATK, VGN, MCHOSE, Zaopin, Darmoshark, Dareu, Kysona, Ajazz)
        0x373B, // ATK / VXE / MCHOSE 1K/4K/8K dongles
        0x3710, // ATK / VXE newer dongles
        0x36A7, // MCHOSE
        0x248A, // Maxxter / CompX OEM
        0x258A, // Sino Wealth / Dareu / E-Dra / Ajazz
        0x260D, // Dareu
        0x1D57  // Beken / Attack Shark
    ];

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

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, [Out] byte[] reportBuffer, uint reportBufferLength);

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

    private sealed class VendorHidReading
    {
        public required string Key { get; init; }
        public required ushort Vid { get; init; }
        public required ushort Pid { get; init; }
        public required string Name { get; init; }
        public required string ProtocolLabel { get; init; }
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
        public int MouseNodeCount { get; set; }
        public int KeyboardNodeCount { get; set; }
    }

    public Task<List<BluetoothDeviceInfo>> QueryUsbReceiversAsync(AppSettings settings, CancellationToken ct = default)
    {
        return Task.Run(() => QueryUsbReceiversSync(settings, ct), ct);
    }

    private List<BluetoothDeviceInfo> QueryUsbReceiversSync(AppSettings settings, CancellationToken ct)
    {
        var usbContainers = ScanPresentUsbWirelessContainers();
        var (vendorReadings, probedOfflineVidPids) = QueryAllVendorHidDevices(ct);
        var results = new List<BluetoothDeviceInfo>();
        var now = DateTime.Now;
        var matchedVidPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Add all vendor HID devices that returned valid battery/connection telemetry
        foreach (var reading in vendorReadings)
        {
            var vidPid = $"{reading.Vid:X4}:{reading.Pid:X4}";
            matchedVidPids.Add(vidPid);

            var matchingContainer = usbContainers.Values.FirstOrDefault(c =>
                string.Equals(c.VidPid, vidPid, StringComparison.OrdinalIgnoreCase));

            var category = ClassifyUsbDevice(reading.Name, matchingContainer, reading.Vid);
            var id = $"USB_{reading.Key}";
            var connLabel = reading.IsConnected && reading.IsCharging
                ? $"{reading.ProtocolLabel} • Đang sạc"
                : reading.ProtocolLabel;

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

        // 2. Add other present wireless USB receivers not covered by a vendor battery protocol
        foreach (var container in usbContainers.Values)
        {
            if (string.IsNullOrWhiteSpace(container.VidPid) || matchedVidPids.Contains(container.VidPid))
                continue;

            var name = container.Name ?? $"USB Receiver ({container.VidPid})";
            var category = ClassifyUsbDevice(name, container, container.Vid);
            var id = $"USB_{container.Vid:X4}_{container.Pid:X4}";
            // If we actively probed this dongle's vendor protocol and the peripheral did not respond,
            // the dongle is plugged in but the wireless device itself is powered off / disconnected.
            var isConnected = !probedOfflineVidPids.Contains(container.VidPid);

            results.Add(new BluetoothDeviceInfo
            {
                Id = id,
                Name = name,
                Category = category,
                BatteryPercent = null,
                IsConnected = isConnected,
                ConnectionType = "USB 2.4GHz Receiver",
                LastUpdated = now,
                ShowOnTaskbar = settings.ShouldShowOnTaskbar(id, category)
            });
        }

        return results;
    }

    private (List<VendorHidReading> Readings, HashSet<string> ProbedOfflineVidPids) QueryAllVendorHidDevices(CancellationToken ct)
    {
        var readings = new List<VendorHidReading>();
        var probedOfflineVidPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hidPaths = EnumerateHidDevicePaths();
        var queriedCollections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in hidPaths)
        {
            if (ct.IsCancellationRequested) break;
            if (!TryParseVidPidFromHidPath(path, out var pathVid, out _)) continue;

            var isSupportedVid = pathVid is VidLogitech or VidRazer or VidSteelSeries or VidHyperX1 or VidHyperX2
                                     or VidSony or VidGameSir or VidOnMicro or VidFlydigiLegacy or VidFlydigiNew
                                 || CompXCompatibleVids.Contains(pathVid);
            if (!isSupportedVid) continue;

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
                if (!HidD_GetAttributes(handle, ref attrs)) continue;

                if (!HidD_GetPreparsedData(handle, out var preparsed)) continue;

                HIDP_CAPS caps;
                try
                {
                    if (HidP_GetCaps(preparsed, out caps) <= 0) continue;
                }
                finally
                {
                    HidD_FreePreparsedData(preparsed);
                }

                var collectionKey = $"{attrs.VendorID:X4}:{attrs.ProductID:X4}:{caps.UsagePage:X4}:{caps.Usage:X4}:{caps.OutputReportByteLength}:{caps.FeatureReportByteLength}";
                if (!queriedCollections.Add(collectionKey)) continue;

                var productName = GetProductString(handle) ?? $"USB Device ({attrs.VendorID:X4}:{attrs.ProductID:X4})";

                var vidPidKey = $"{attrs.VendorID:X4}:{attrs.ProductID:X4}";

                // --- 1. Logitech (HID++ 2.0 & G435 0ADF) ---
                if (attrs.VendorID == VidLogitech)
                {
                    if (attrs.ProductID == PidLogitechG435 && caps.UsagePage == 0xFF00 && caps.OutputReportByteLength == 65 && caps.InputReportByteLength == 65)
                    {
                        var g435 = QueryLogitechG435Crc64(handle, attrs.VendorID, attrs.ProductID, productName);
                        if (g435 is not null) readings.Add(g435);
                        else probedOfflineVidPids.Add(vidPidKey);
                    }
                    else if (caps.UsagePage is 0xFF00 or 0xFF43 && caps.OutputReportByteLength >= 7 && caps.InputReportByteLength >= 7)
                    {
                        var before = readings.Count;
                        QueryLogitechHidpp(handle, caps, attrs.VendorID, attrs.ProductID, productName, readings, ct);
                        if (readings.Count == before) probedOfflineVidPids.Add(vidPidKey);
                    }
                }
                // --- 2. OnMicro / Inphic 2.4GHz Mouse Receiver (VID 0x32C2, UsagePage 0xFF0F, cmd 0E 20) ---
                else if (attrs.VendorID == VidOnMicro && caps.UsagePage == 0xFF0F && caps.OutputReportByteLength >= 16 && caps.InputReportByteLength >= 16)
                {
                    var onmicro = QueryOnMicroMouse(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (onmicro is not null) readings.Add(onmicro);
                    else probedOfflineVidPids.Add(vidPidKey);
                }
                // --- 3. GameSir Wireless Gamepad Dongle (VID 0x3537, UsagePage 0xFF7A, 65-byte cmd 00 01 01) ---
                else if (attrs.VendorID == VidGameSir && caps.UsagePage == 0xFF7A && caps.OutputReportByteLength >= 65 && caps.InputReportByteLength >= 65)
                {
                    var gs = QueryGameSirDongle(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (gs is not null) readings.Add(gs);
                    else probedOfflineVidPids.Add(vidPidKey);
                }
                // --- 3b. Flydigi Wireless Controller (VID 0x04B4 / 0x37D7, UsagePage 0xFFA0) ---
                else if (attrs.VendorID is VidFlydigiLegacy or VidFlydigiNew && caps.UsagePage == 0xFFA0 && caps.InputReportByteLength >= 32)
                {
                    var fd = QueryFlydigiVendorHid(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (fd is not null) readings.Add(fd);
                    else probedOfflineVidPids.Add(vidPidKey);
                }
                // --- 4. CompX / VXE / ATK / MCHOSE / Attack Shark / Zaopin / Darmoshark / Dareu / E-Dra / Ajazz ---
                else if (CompXCompatibleVids.Contains(attrs.VendorID) && caps.UsagePage >= 0xFF00)
                {
                    var compx = QueryCompXDevice(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (compx is not null) readings.Add(compx);
                    else probedOfflineVidPids.Add(vidPidKey);
                }
                // --- 3. Razer Wireless (90-byte Feature Report) ---
                else if (attrs.VendorID == VidRazer && caps.FeatureReportByteLength >= 90)
                {
                    var razer = QueryRazerWireless(handle, caps.FeatureReportByteLength, attrs.VendorID, attrs.ProductID, productName);
                    if (razer is not null) readings.Add(razer);
                }
                // --- 4. SteelSeries Wireless (Arctis / Nova) ---
                else if (attrs.VendorID == VidSteelSeries && caps.UsagePage >= 0xFF00 && caps.OutputReportByteLength >= 32 && caps.InputReportByteLength >= 32)
                {
                    var ss = QuerySteelSeriesWireless(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (ss is not null) readings.Add(ss);
                }
                // --- 5. HyperX Wireless (Cloud II / Flight) ---
                else if (attrs.VendorID is VidHyperX1 or VidHyperX2 && caps.UsagePage >= 0xFF00 && caps.OutputReportByteLength >= 20 && caps.InputReportByteLength >= 20)
                {
                    var hx = QueryHyperXWireless(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (hx is not null) readings.Add(hx);
                }
                // --- 6. Sony DualSense / DualShock 4 ---
                else if (attrs.VendorID == VidSony && attrs.ProductID is 0x0CE6 or 0x0DF2 or 0x05C4 or 0x09CC && caps.UsagePage == 0x0001 && caps.Usage == 0x0005)
                {
                    var sony = QuerySonyGamepad(handle, caps, attrs.VendorID, attrs.ProductID, productName);
                    if (sony is not null) readings.Add(sony);
                }
            }
            catch
            {
                // Ignore busy or inaccessible HID collections
            }
        }

        var deduped = readings
            .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.BatteryPercent.HasValue).First())
            .ToList();

        return (deduped, probedOfflineVidPids);
    }

    #region OnMicro / Inphic (VID 0x32C2) & GameSir (VID 0x3537)

    private static VendorHidReading? QueryOnMicroMouse(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        var tx = new byte[caps.OutputReportByteLength];
        tx[0] = 0x0E;
        tx[1] = 0x20;

        if (!WriteOverlapped(handle, tx, timeoutMs: 120)) return null;

        var rx = new byte[caps.InputReportByteLength];
        var deadline = Environment.TickCount64 + 180;
        while (Environment.TickCount64 < deadline)
        {
            var n = ReadOverlapped(handle, rx, (uint)Math.Max(15, deadline - Environment.TickCount64));
            if (n < 10) break;

            if (rx[0] == 0x0E && rx[1] == 0x20)
            {
                var displayName = productName.Equals("2.4G Wireless Receiver", StringComparison.OrdinalIgnoreCase)
                    ? "Inphic / OnMicro Mouse"
                    : productName;

                if (caps.OutputReportByteLength == 16)
                {
                    // 2.4GHz Wireless Dongle mode (e.g. PID 0027, Out=16, In=32):
                    // rx[8] = battery %, rx[9] bit 7 (0x80) = wireless link active
                    var isLinkActive = (rx[9] & 0x80) != 0;
                    if (!isLinkActive)
                    {
                        return new VendorHidReading
                        {
                            Key = $"{vid:X4}_{pid:X4}_ONMICRO",
                            Vid = vid,
                            Pid = pid,
                            Name = displayName,
                            ProtocolLabel = "USB 2.4GHz Mouse",
                            BatteryPercent = null,
                            IsConnected = false,
                            IsCharging = false
                        };
                    }

                    var pct = rx[8];
                    return new VendorHidReading
                    {
                        Key = $"{vid:X4}_{pid:X4}_ONMICRO",
                        Vid = vid,
                        Pid = pid,
                        Name = displayName,
                        ProtocolLabel = "USB 2.4GHz Mouse",
                        BatteryPercent = pct is >= 1 and <= 100 ? pct : null,
                        IsConnected = true,
                        IsCharging = false
                    };
                }
                else
                {
                    // Direct Wired USB / Charging mode (e.g. PID 0024, Out=32, In=32):
                    // rx[17] = battery % (rx[8] is a config byte in wired mode, not battery)
                    if (n < 18) continue;
                    var pct = rx[17];
                    return new VendorHidReading
                    {
                        Key = $"{vid:X4}_{pid:X4}_ONMICRO",
                        Vid = vid,
                        Pid = pid,
                        Name = displayName,
                        ProtocolLabel = "USB Có dây",
                        BatteryPercent = pct is >= 1 and <= 100 ? pct : null,
                        IsConnected = true,
                        IsCharging = true
                    };
                }
            }
        }

        return null;
    }

    private static VendorHidReading? QueryGameSirDongle(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        var tx = new byte[caps.OutputReportByteLength];
        tx[0] = 0x00;
        tx[1] = 0x01;
        tx[2] = 0x01;

        if (!WriteOverlapped(handle, tx, timeoutMs: 120)) return null;

        var rx = new byte[caps.InputReportByteLength];
        var deadline = Environment.TickCount64 + 250;
        while (Environment.TickCount64 < deadline)
        {
            var n = ReadOverlapped(handle, rx, (uint)Math.Max(15, deadline - Environment.TickCount64));
            if (n < 20) break;

            if (rx[0] == 0x00 && rx[1] == 0x01)
            {
                var rawBat = rx[19];
                var isCharging = rawBat == 0xFF;
                var isConnected = rawBat is >= 1 and <= 100 || isCharging;
                int? pct = rawBat is >= 1 and <= 100 ? rawBat : null;

                var displayName = string.IsNullOrWhiteSpace(productName)
                                  || productName.Contains("XBOX 360", StringComparison.OrdinalIgnoreCase)
                    ? "GameSir Wireless Controller"
                    : productName;

                return new VendorHidReading
                {
                    Key = $"{vid:X4}_{pid:X4}_GAMESIR",
                    Vid = vid,
                    Pid = pid,
                    Name = displayName,
                    ProtocolLabel = "USB Receiver (GameSir)",
                    BatteryPercent = pct,
                    IsConnected = isConnected,
                    IsCharging = isCharging
                };
            }
        }

        return null;
    }

    private static VendorHidReading? QueryFlydigiVendorHid(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        // Flydigi Vader / Apex / Direwolf vendor HID collection (0xFFA0): 32-byte status frame
        // Byte 11: high nibble = charging state (0=battery, 1=charging, 2=full), low nibble = level (0..5 -> *20%)
        var rx = new byte[caps.InputReportByteLength];
        var n = ReadOverlapped(handle, rx, timeoutMs: 200);
        if (n < 12) return null;

        var offset = n == 33 ? 1 : 0; // Account for optional leading Report ID byte
        var batByte = rx[offset + 11];
        var chgState = (batByte >> 4) & 0x0F;
        var levelStep = batByte & 0x0F;
        if (levelStep > 5) return null;

        var pct = Math.Clamp(levelStep * 20, 5, 100);
        var displayName = string.IsNullOrWhiteSpace(productName) ? "Flydigi Wireless Controller" : productName;

        return new VendorHidReading
        {
            Key = $"{vid:X4}_{pid:X4}_FLYDIGI",
            Vid = vid,
            Pid = pid,
            Name = displayName,
            ProtocolLabel = "USB Receiver (Flydigi)",
            BatteryPercent = pct,
            IsConnected = true,
            IsCharging = chgState == 1
        };
    }

    #endregion

    #region CompX / VXE / ATK / MCHOSE / Attack Shark / Dareu / E-Dra / Zaopin / Darmoshark

    private static VendorHidReading? QueryCompXDevice(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        var outLen = (int)caps.OutputReportByteLength;
        var inLen = (int)caps.InputReportByteLength;
        if (outLen < 17 || inLen < 17) return null;

        // Variant A: Standard CompX 17-byte protocol (UsagePage 0xFF02, Report ID 0x08, Cmd 0x04, Checksum 0x49)
        if (outLen == 17 || caps.UsagePage == 0xFF02)
        {
            var tx = new byte[outLen];
            tx[0] = 0x08; // Report ID
            tx[1] = 0x04; // GetBatteryLevel
            tx[16] = 0x49; // Checksum (0x55 - (0x08 + 0x04)) & 0xFF

            if (WriteOverlapped(handle, tx, timeoutMs: 120))
            {
                var rx = new byte[inLen];
                var deadline = Environment.TickCount64 + 180;
                while (Environment.TickCount64 < deadline)
                {
                    var n = ReadOverlapped(handle, rx, (uint)Math.Max(15, deadline - Environment.TickCount64));
                    if (n < 10) break;

                    if (rx[0] == 0x08 && rx[1] == 0x04)
                    {
                        var pct = rx[6];
                        var charging = rx[7] == 0x01;
                        if (pct is >= 1 and <= 100)
                        {
                            return new VendorHidReading
                            {
                                Key = $"{vid:X4}_{pid:X4}_COMPX",
                                Vid = vid,
                                Pid = pid,
                                Name = productName,
                                ProtocolLabel = "USB Receiver (CompX)",
                                BatteryPercent = pct,
                                IsConnected = true,
                                IsCharging = charging
                            };
                        }
                        // If pct == 0, check voltage bytes 8..9 (big-endian mV)
                        var mv = (rx[8] << 8) | rx[9];
                        if (mv is >= 3000 and <= 4500)
                        {
                            return new VendorHidReading
                            {
                                Key = $"{vid:X4}_{pid:X4}_COMPX",
                                Vid = vid,
                                Pid = pid,
                                Name = productName,
                                ProtocolLabel = "USB Receiver (CompX)",
                                BatteryPercent = EstimateLiPoPercent(mv),
                                IsConnected = true,
                                IsCharging = charging
                            };
                        }
                    }
                }
            }
        }

        // Variant B: CompX 65-byte protocol (00 0D B0 01 00 00 00 05 ...)
        if (outLen == 65 && inLen == 65)
        {
            var tx = new byte[65];
            tx[0] = 0x00;
            tx[1] = 0x0D;
            tx[2] = 0xB0;
            tx[3] = 0x01;
            tx[7] = 0x05;

            if (WriteOverlapped(handle, tx, timeoutMs: 120))
            {
                var rx = new byte[65];
                var deadline = Environment.TickCount64 + 180;
                while (Environment.TickCount64 < deadline)
                {
                    var n = ReadOverlapped(handle, rx, (uint)Math.Max(15, deadline - Environment.TickCount64));
                    if (n < 12) break;

                    if (rx[7] == 0x05 && rx[9] <= 100)
                    {
                        var pct = rx[9];
                        if (pct == 0 && rx[10] == 0) continue; // Offline / no mouse connected
                        return new VendorHidReading
                        {
                            Key = $"{vid:X4}_{pid:X4}_COMPX65",
                            Vid = vid,
                            Pid = pid,
                            Name = productName,
                            ProtocolLabel = "USB Receiver (2.4GHz)",
                            BatteryPercent = pct,
                            IsConnected = true,
                            IsCharging = rx[10] == 0x01
                        };
                    }
                }
            }
        }

        return null;
    }

    #endregion

    #region Razer Wireless (90-byte Feature Report)

    private static VendorHidReading? QueryRazerWireless(
        SafeFileHandle handle,
        ushort featureLen,
        ushort vid,
        ushort pid,
        string productName)
    {
        var bufLen = Math.Max((int)featureLen, 91);
        byte[] txIds = [0x1F, 0x3F];

        foreach (var txId in txIds)
        {
            var resp = SendRazerFeatureCommand(handle, bufLen, txId, cmdClass: 0x07, cmdId: 0x80, dataSize: 0x02);
            if (resp is null) continue;

            // Response payload starts at index 1 (after Report ID 0x00):
            // [1]=status (0x02=success), [7]=cmdClass, [8]=cmdId, [10]=battery (0..255)
            if (resp[1] == 0x02 && resp[7] == 0x07 && resp[8] == 0x80)
            {
                var rawBat = resp[10];
                var pct = (int)Math.Clamp(Math.Round(rawBat * 100.0 / 255.0), 0, 100);

                var isCharging = false;
                var chgResp = SendRazerFeatureCommand(handle, bufLen, txId, cmdClass: 0x07, cmdId: 0x84, dataSize: 0x02);
                if (chgResp is not null && chgResp[1] == 0x02 && chgResp[7] == 0x07 && chgResp[8] == 0x84)
                {
                    isCharging = chgResp[10] == 0x01;
                }

                return new VendorHidReading
                {
                    Key = $"{vid:X4}_{pid:X4}_RAZER",
                    Vid = vid,
                    Pid = pid,
                    Name = productName,
                    ProtocolLabel = "USB Receiver (Razer)",
                    BatteryPercent = pct,
                    IsConnected = true,
                    IsCharging = isCharging
                };
            }
        }

        return null;
    }

    private static byte[]? SendRazerFeatureCommand(
        SafeFileHandle handle,
        int bufLen,
        byte transactionId,
        byte cmdClass,
        byte cmdId,
        byte dataSize)
    {
        var buf = new byte[bufLen];
        buf[0] = 0x00;          // Report ID
        buf[1] = 0x00;          // Status: new command
        buf[2] = transactionId; // Transaction ID
        buf[6] = dataSize;      // Data size
        buf[7] = cmdClass;      // Command class
        buf[8] = cmdId;         // Command ID

        // XOR checksum of payload bytes 2..87 (i.e. buf[3..88]) stored at payload byte 88 (buf[89])
        byte crc = 0;
        for (var i = 3; i <= 88 && i < bufLen; i++)
        {
            crc ^= buf[i];
        }
        if (bufLen > 89) buf[89] = crc;

        if (!HidD_SetFeature(handle, buf, (uint)bufLen))
            return null;

        Thread.Sleep(35);

        var resp = new byte[bufLen];
        resp[0] = 0x00;
        if (!HidD_GetFeature(handle, resp, (uint)bufLen))
            return null;

        return resp;
    }

    #endregion

    #region SteelSeries & HyperX & Sony Gamepad

    private static VendorHidReading? QuerySteelSeriesWireless(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        // Arctis 7 / 9 / Nova 7 battery query: [0x00, 0x06, 0x18] or [0x00, 0xB0]
        var tx = new byte[caps.OutputReportByteLength];
        tx[0] = 0x00;
        tx[1] = 0x06;
        tx[2] = 0x18;

        if (!WriteOverlapped(handle, tx, timeoutMs: 120)) return null;

        var rx = new byte[caps.InputReportByteLength];
        var n = ReadOverlapped(handle, rx, timeoutMs: 180);
        if (n >= 5 && rx[1] == 0x06 && rx[2] == 0x18 && rx[3] <= 100)
        {
            return new VendorHidReading
            {
                Key = $"{vid:X4}_{pid:X4}_SS",
                Vid = vid,
                Pid = pid,
                Name = productName,
                ProtocolLabel = "USB Receiver (SteelSeries)",
                BatteryPercent = rx[3],
                IsConnected = true,
                IsCharging = false
            };
        }

        return null;
    }

    private static VendorHidReading? QueryHyperXWireless(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        // HyperX Cloud II Wireless (0951:1718 / 03F0:018B) battery query
        if (pid is not (0x1718 or 0x018B)) return null;

        var tx = new byte[caps.OutputReportByteLength];
        tx[0] = 0x06;
        tx[1] = 0xFF;
        tx[2] = 0xBB;
        tx[3] = 0x02;

        if (!WriteOverlapped(handle, tx, timeoutMs: 120)) return null;

        var rx = new byte[caps.InputReportByteLength];
        var n = ReadOverlapped(handle, rx, timeoutMs: 180);
        if (n >= 8 && rx[0] == 0x06 && rx[1] == 0xFF && rx[2] == 0xBB && rx[3] == 0x02 && rx[7] <= 100)
        {
            return new VendorHidReading
            {
                Key = $"{vid:X4}_{pid:X4}_HX",
                Vid = vid,
                Pid = pid,
                Name = productName,
                ProtocolLabel = "USB Receiver (HyperX)",
                BatteryPercent = rx[7],
                IsConnected = true,
                IsCharging = false
            };
        }

        return null;
    }

    private static VendorHidReading? QuerySonyGamepad(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName)
    {
        var rx = new byte[caps.InputReportByteLength];
        var n = ReadOverlapped(handle, rx, timeoutMs: 120);
        if (n < 55) return null;

        // DualSense USB (Report 0x01, byte 53) or BT (Report 0x31, byte 54)
        if (pid is 0x0CE6 or 0x0DF2)
        {
            var batByte = rx[0] == 0x01 ? rx[53] : (rx[0] == 0x31 && n > 54 ? rx[54] : (byte)0xFF);
            if (batByte != 0xFF)
            {
                var level = Math.Min(10, (batByte & 0x0F) + 1) * 10;
                var charging = ((batByte >> 4) & 0x0F) is 1 or 2;
                return new VendorHidReading
                {
                    Key = $"{vid:X4}_{pid:X4}_SONY",
                    Vid = vid,
                    Pid = pid,
                    Name = string.IsNullOrWhiteSpace(productName) ? "DualSense Wireless Controller" : productName,
                    ProtocolLabel = "PlayStation HID",
                    BatteryPercent = level,
                    IsConnected = true,
                    IsCharging = charging
                };
            }
        }

        return null;
    }

    #endregion

    #region Logitech HID++ 2.0 & G435 (046D:0ADF)

    private static void QueryLogitechHidpp(
        SafeFileHandle handle,
        HIDP_CAPS caps,
        ushort vid,
        ushort pid,
        string productName,
        List<VendorHidReading> readings,
        CancellationToken ct)
    {
        var outReportLen = (int)caps.OutputReportByteLength;
        var inReportLen = (int)caps.InputReportByteLength;
        var reportId = outReportLen >= 20 ? ReportIdLong : ReportIdShort;

        var directReading = ProbeHidppDeviceIndex(handle, reportId, outReportLen, inReportLen, vid, pid, 0xFF, productName);
        if (directReading is not null)
        {
            readings.Add(directReading);
            return;
        }

        for (byte slot = 1; slot <= 6; slot++)
        {
            if (ct.IsCancellationRequested) break;
            var slotReading = ProbeHidppDeviceIndex(handle, reportId, outReportLen, inReportLen, vid, pid, slot, productName);
            if (slotReading is not null)
            {
                readings.Add(slotReading);
            }
        }
    }

    private static VendorHidReading? ProbeHidppDeviceIndex(
        SafeFileHandle handle,
        byte reportId,
        int outReportLen,
        int inReportLen,
        ushort vid,
        ushort pid,
        byte devIdx,
        string fallbackName)
    {
        var unifiedIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatUnifiedBattery, out var responded);
        if (!responded) return null;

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

        return new VendorHidReading
        {
            Key = $"{vid:X4}_{pid:X4}_{devIdx:X2}",
            Vid = vid,
            Pid = pid,
            Name = resolvedName,
            ProtocolLabel = "USB Receiver (HID++)",
            BatteryPercent = batteryPercent,
            IsConnected = true,
            IsCharging = isCharging
        };
    }

    private static byte GetHidppFeatureIndex(SafeFileHandle handle, byte reportId, int outReportLen, int inReportLen, byte devIdx, ushort featureId, out bool deviceResponded)
    {
        deviceResponded = false;
        var resp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, 0x00, 0x00, (byte)(featureId >> 8), (byte)(featureId & 0xFF));
        if (resp is null || resp.Length < 5) return 0;
        if (resp[2] is 0xFF or 0x8F) return 0;
        deviceResponded = true;
        return resp[4];
    }

    private static string? TryReadHidppDeviceName(SafeFileHandle handle, byte reportId, int outReportLen, int inReportLen, byte devIdx)
    {
        var nameFeatIdx = GetHidppFeatureIndex(handle, reportId, outReportLen, inReportLen, devIdx, FeatDeviceName, out _);
        if (nameFeatIdx == 0) return null;

        var countResp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, nameFeatIdx, 0x00);
        if (countResp is null || countResp.Length < 5) return null;

        var totalLen = Math.Min((int)countResp[4], 48);
        if (totalLen <= 0) return null;

        var bytes = new List<byte>(totalLen);
        var chunkSize = Math.Max(1, Math.Min(outReportLen, 20) - 4);
        for (var offset = 0; offset < totalLen; offset += chunkSize)
        {
            var chunkResp = SendHidppCommand(handle, reportId, outReportLen, inReportLen, devIdx, nameFeatIdx, 0x01, (byte)offset);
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

    private static byte[]? SendHidppCommand(SafeFileHandle handle, byte reportId, int outReportLen, int inReportLen, byte devIdx, byte featureIndex, byte functionId, byte param0 = 0, byte param1 = 0, byte param2 = 0)
    {
        var outBuf = new byte[outReportLen];
        outBuf[0] = reportId;
        outBuf[1] = devIdx;
        outBuf[2] = featureIndex;
        outBuf[3] = (byte)((functionId << 4) | (SwId & 0x0F));
        if (outReportLen > 4) outBuf[4] = param0;
        if (outReportLen > 5) outBuf[5] = param1;
        if (outReportLen > 6) outBuf[6] = param2;

        if (!WriteOverlapped(handle, outBuf, timeoutMs: 120)) return null;

        var inBuf = new byte[inReportLen];
        var deadline = Environment.TickCount64 + 150;
        while (Environment.TickCount64 < deadline)
        {
            var n = ReadOverlapped(handle, inBuf, (uint)Math.Max(15, deadline - Environment.TickCount64));
            if (n < 5) break;
            if (inBuf[1] != devIdx) continue;
            if (inBuf[2] is 0xFF or 0x8F) return inBuf[..n];
            if (inBuf[2] == featureIndex && (inBuf[3] & 0x0F) == SwId) return inBuf[..n];
        }
        return null;
    }

    private static VendorHidReading? QueryLogitechG435Crc64(SafeFileHandle handle, ushort vid, ushort pid, string productName)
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
                WriteOverlapped(handle, G435MakeFrame(0x85, disable), timeoutMs: 120);
            }
        }

        if (millivolts < 2500 || millivolts > 4500) return null;

        return new VendorHidReading
        {
            Key = $"{vid:X4}_{pid:X4}_FF",
            Vid = vid,
            Pid = pid,
            Name = productName,
            ProtocolLabel = "USB Receiver (Lightspeed)",
            BatteryPercent = EstimateLiPoPercent(millivolts),
            IsConnected = true,
            IsCharging = false
        };
    }

    private static bool G435SendPa(SafeFileHandle handle, byte category, byte lengthField, byte[] payload, ref byte sequence, uint waitMs, out int millivolts)
    {
        var currentSeq = sequence++;
        var body = new byte[5 + payload.Length];
        body[0] = 0x50;
        body[1] = 0x41;
        body[2] = category;
        body[3] = currentSeq;
        body[4] = lengthField;
        Array.Copy(payload, 0, body, 5, payload.Length);
        return G435Transact(handle, 0x80, body, waitMs, category == 0x06 ? currentSeq : -1, out millivolts);
    }

    private static bool G435Transact(SafeFileHandle handle, byte command, byte[] body, uint waitMs, int expectedBatterySeq, out int millivolts)
    {
        millivolts = -1;
        if (!WriteOverlapped(handle, G435MakeFrame(command, body), timeoutMs: 150)) return false;

        var inBuf = new byte[65];
        var deadline = Environment.TickCount64 + waitMs;
        while (Environment.TickCount64 < deadline)
        {
            var n = ReadOverlapped(handle, inBuf, (uint)Math.Max(10, deadline - Environment.TickCount64));
            if (n <= 0) break;
            if (expectedBatterySeq >= 0)
            {
                var start = n == 65 ? 1 : 0;
                var mv = G435ParseBatteryForSequence(inBuf, start, n - start, expectedBatterySeq);
                if (mv >= 0) { millivolts = mv; return true; }
            }
        }
        return true;
    }

    private static byte[] G435MakeFrame(byte command, byte[] body)
    {
        var output = new byte[65];
        output[0] = 0x00;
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
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }

    private static int G435ParseBatteryForSequence(byte[] bytes, int startOffset, int length, int sequence)
    {
        for (var offset = startOffset; offset + 15 <= startOffset + length; offset++)
        {
            if (bytes[offset] != 0x50 || bytes[offset + 1] != 0x49) continue;
            if (bytes[offset + 2] is not (1 or 6)) continue;
            var payloadLen = bytes[offset + 8] + (bytes[offset + 9] << 8);
            if (payloadLen < 5 || payloadLen > (startOffset + length) - offset - 10) continue;
            if (bytes[offset + 10] != 6 || (bytes[offset + 11] & 0x80) == 0 || bytes[offset + 12] != 0) continue;
            if (sequence >= 0 && (bytes[offset + 11] & 0x7F) != (sequence & 0x7F)) continue;
            var mv = bytes[offset + 13] | (bytes[offset + 14] << 8);
            if (mv is >= 2500 and <= 4500) return mv;
        }
        return -1;
    }

    #endregion

    #region Overlapped I/O & PnP Scanning

    private static bool WriteOverlapped(SafeFileHandle handle, byte[] buffer, uint timeoutMs)
    {
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlappedEx { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        if (WriteFile(handle, buffer, (uint)buffer.Length, out _, ref ov)) return true;
        if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
        if (WaitForSingleObject(ov.EventHandle, timeoutMs) == WAIT_OBJECT_0)
            return GetOverlappedResult(handle, ref ov, out _, false);
        CancelIoEx(handle, ref ov);
        GetOverlappedResult(handle, ref ov, out _, true);
        return false;
    }

    private static int ReadOverlapped(SafeFileHandle handle, byte[] buffer, uint timeoutMs)
    {
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlappedEx { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        if (ReadFile(handle, buffer, (uint)buffer.Length, out var bytesRead, ref ov)) return (int)bytesRead;
        if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return 0;
        if (WaitForSingleObject(ov.EventHandle, timeoutMs) == WAIT_OBJECT_0)
            return GetOverlappedResult(handle, ref ov, out bytesRead, false) ? (int)bytesRead : 0;
        CancelIoEx(handle, ref ov);
        GetOverlappedResult(handle, ref ov, out _, true);
        return 0;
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
                continue;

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
                var trimmed = devClass.Trim();
                info.Classes.Add(trimmed);
                if (trimmed.Equals("Mouse", StringComparison.OrdinalIgnoreCase)) info.MouseNodeCount++;
                else if (trimmed.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)) info.KeyboardNodeCount++;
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
            if (LooksLikeWirelessReceiver(info.Name, info.Vid))
            {
                wireless[kvp.Key] = info;
            }
        }

        return wireless;
    }

    private static bool LooksLikeWirelessReceiver(string name, ushort vid)
    {
        var lower = name.ToLowerInvariant();
        string[] keywords =
        [
            "wireless", "receiver", "dongle", "2.4g", "2.4 ghz",
            "lightspeed", "unifying", "logi bolt", "hyperspeed", "slipstream",
            "vxe", "atk ", "mchose", "attack shark", "zaopin", "darmoshark",
            "dareu", "e-dra", "edra", "rapoo", "aula", "royal kludge", "keychron",
            "flydigi", "dune fox", "vader", "direwolf", "gamesir", "8bitdo"
        ];
        foreach (var k in keywords)
        {
            if (lower.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return CompXCompatibleVids.Contains(vid) || vid is VidOnMicro or VidGameSir or VidFlydigiLegacy or VidFlydigiNew;
    }

    private static DeviceCategory ClassifyUsbDevice(string name, UsbContainerInfo? container, ushort vid = 0)
    {
        if (vid == VidOnMicro) return DeviceCategory.Mouse;
        if (vid is VidGameSir or VidFlydigiLegacy or VidFlydigiNew) return DeviceCategory.Gamepad;

        var lower = name.ToLowerInvariant();

        if (ContainsAny(lower, "controller", "gamepad", "xbox", "dualsense", "dualshock", "flydigi", "dune fox", "vader", "direwolf", "gamesir", "8bitdo"))
            return DeviceCategory.Gamepad;

        if (ContainsAny(lower, "headset", "headphone", "earbud", "g435", "g733", "g535", "arctis", "cloud ", "hs80", "virtuoso", "barracuda", "blackshark", "mchose v9", "mchose s9", "dareu eh", "edra eh"))
            return DeviceCategory.Headphones;

        if (ContainsAny(lower,
                "mouse", "vxe", "rise+", "r1 se", "r1 pro", "mad r", "dragonfly", "atk f1", "atk x1", "atk z1", "atk a9",
                "mchose a5", "mchose a7", "mchose l7", "mchose m7", "mchose g3", "mchose ax5",
                "attack shark", "zaopin", "darmoshark", "aj139", "aj159", "aj179", "aj199",
                "dareu a950", "dareu em", "e-dra em", "edra em", "rapoo vt", "delux m800", "delux m900",
                "g pro", "superlight", "g304", "g305", "g502", "mx master", "viper", "deathadder", "basilisk", "orochi", "aerox"))
            return DeviceCategory.Mouse;

        if (ContainsAny(lower,
                "keyboard", "mx keys", "keychron", "m71", "aula ", "mchose g75", "mchose gx87", "mchose k99",
                "dareu ek", "e-dra ek", "edra ek", "akko", "monsgeek", "royal kludge", "rk", "ak820", "rainy75", "blackwidow", "huntsman"))
            return DeviceCategory.Keyboard;

        if (container is not null)
        {
            if (container.Classes.Contains("MEDIA") || container.Classes.Contains("AudioEndpoint")) return DeviceCategory.Headphones;
            var hasMouse = container.Classes.Contains("Mouse");
            var hasKeyboard = container.Classes.Contains("Keyboard");
            if (hasMouse && !hasKeyboard) return DeviceCategory.Mouse;
            if (hasKeyboard && !hasMouse) return DeviceCategory.Keyboard;
            if (hasMouse && hasKeyboard)
                return container.KeyboardNodeCount > container.MouseNodeCount ? DeviceCategory.Keyboard : DeviceCategory.Mouse;
        }

        return DeviceCategory.Other;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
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

    private static bool TryParseVidPidFromHidPath(string path, out ushort vid, out ushort pid) =>
        TryParseVidPid(path, out vid, out pid);

    private static List<string> EnumerateHidDevicePaths()
    {
        var paths = new List<string>();
        HidD_GetHidGuid(out var hidGuid);

        var devInfo = SetupDiGetClassDevsW(in hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return paths;

        try
        {
            uint index = 0;
            var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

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
                        var path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                        if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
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
        if (!HidD_GetProductString(handle, buf, (uint)(buf.Length * 2))) return null;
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

    #endregion
}
