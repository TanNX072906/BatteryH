using System.Runtime.InteropServices;
using System.Text;
using BatteryH.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BatteryH.Services;

public sealed class BluetoothBatteryService
{
    private const uint CR_SUCCESS = 0x00000000;
    private const uint CR_BUFFER_SMALL = 0x0000001A;
    private const uint CM_GETIDLIST_FILTER_NONE = 0x00000000;
    private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;

    private static readonly Guid HostContainerGuid = new("00000000-0000-0000-FFFF-FFFFFFFFFFFF");

    // Standard Windows DEVPKEY definitions
    private static readonly DEVPROPKEY DEVPKEY_Bluetooth_Battery = new(new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
    private static readonly DEVPROPKEY DEVPKEY_Bluetooth_DeviceAddress = new(new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A"), 1);
    private static readonly DEVPROPKEY DEVPKEY_Device_ContainerId = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    private static readonly DEVPROPKEY DEVPKEY_NAME = new(new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC"), 10);
    private static readonly DEVPROPKEY DEVPKEY_Device_Class = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 9);
    private static readonly DEVPROPKEY DEVPKEY_Device_HardwareIds = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 3);
    private static readonly DEVPROPKEY DEVPKEY_Device_IsConnected = new(new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;

        public DEVPROPKEY(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] Buffer, uint BufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DEVPROPKEY PropertyKey,
        out uint PropertyType,
        [Out] byte[]? PropertyBuffer,
        ref uint PropertyBufferSize,
        uint ulFlags);

    private sealed class ContainerAggregate
    {
        public Guid ContainerId { get; init; }
        public string? BluetoothAddress { get; set; }
        public string? PrimaryName { get; set; }
        public string? FallbackName { get; set; }
        public int? BatteryPercent { get; set; }
        public bool IsConnected { get; set; }
        public bool IsBle { get; set; }
        public bool IsClassic { get; set; }
        public HashSet<string> Classes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int MouseNodeCount { get; set; }
        public int KeyboardNodeCount { get; set; }
        public HashSet<string> InstanceIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> HardwareIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<List<BluetoothDeviceInfo>> QueryDevicesAsync(AppSettings settings, bool forceUncachedBle = false, CancellationToken ct = default)
    {
        var aggregated = await Task.Run(ScanPnpBluetoothDevices, ct);

        // Supplement connected BLE devices missing PnP battery info via WinRT GATT Battery Service (0x180F)
        var bleNeedingBattery = aggregated.Values
            .Where(a => a.IsConnected && a.IsBle && !a.BatteryPercent.HasValue && !string.IsNullOrWhiteSpace(a.BluetoothAddress))
            .ToList();

        if (bleNeedingBattery.Count > 0)
        {
            await SupplementWithBleGattAsync(bleNeedingBattery, forceUncachedBle, ct);
        }

        var results = new List<BluetoothDeviceInfo>(aggregated.Count);
        var now = DateTime.Now;

        foreach (var agg in aggregated.Values)
        {
            var name = CleanDeviceName(agg.PrimaryName ?? agg.FallbackName);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var id = !string.IsNullOrWhiteSpace(agg.BluetoothAddress)
                ? agg.BluetoothAddress.ToUpperInvariant()
                : agg.ContainerId.ToString("D").ToUpperInvariant();

            var category = ClassifyDevice(name, agg);
            var connType = (agg.IsBle, agg.IsClassic) switch
            {
                (true, true) => "Bluetooth Dual",
                (true, false) => "Bluetooth LE",
                (false, true) => "Bluetooth Classic",
                _ => "Bluetooth"
            };

            results.Add(new BluetoothDeviceInfo
            {
                Id = id,
                BluetoothAddress = agg.BluetoothAddress,
                Name = name,
                Category = category,
                BatteryPercent = agg.BatteryPercent,
                IsConnected = agg.IsConnected,
                ConnectionType = connType,
                LastUpdated = now,
                ShowOnTaskbar = settings.ShouldShowOnTaskbar(id, category)
            });
        }

        // Deduplicate by Id just in case
        return results
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.IsConnected).ThenByDescending(x => x.BatteryPercent.HasValue).First())
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.ShowOnTaskbar)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static Dictionary<Guid, ContainerAggregate> ScanPnpBluetoothDevices()
    {
        var deviceIds = GetAllDeviceInstanceIds();
        var bluetoothContainers = new HashSet<Guid>();
        var allNodes = new List<(string InstanceId, uint DevInst, Guid ContainerId)>(deviceIds.Count);

        foreach (var instanceId in deviceIds)
        {
            if (CM_Locate_DevNodeW(out var devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            {
                continue;
            }

            var containerId = GetGuidProperty(devInst, DEVPKEY_Device_ContainerId);
            if (!containerId.HasValue || containerId.Value == Guid.Empty || containerId.Value == HostContainerGuid)
            {
                continue;
            }

            allNodes.Add((instanceId, devInst, containerId.Value));

            if (IsBluetoothDeviceNode(instanceId))
            {
                bluetoothContainers.Add(containerId.Value);
            }
        }

        var map = new Dictionary<Guid, ContainerAggregate>();
        foreach (var cid in bluetoothContainers)
        {
            map[cid] = new ContainerAggregate { ContainerId = cid };
        }

        foreach (var (instanceId, devInst, containerId) in allNodes)
        {
            if (!map.TryGetValue(containerId, out var agg))
            {
                continue;
            }

            agg.InstanceIds.Add(instanceId);

            if (instanceId.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase) ||
                instanceId.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase))
            {
                agg.IsBle = true;
            }
            else if (instanceId.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase))
            {
                agg.IsClassic = true;
            }

            var btAddr = GetStringProperty(devInst, DEVPKEY_Bluetooth_DeviceAddress);
            if (!string.IsNullOrWhiteSpace(btAddr))
            {
                agg.BluetoothAddress = btAddr.Trim();
            }

            var battery = GetByteProperty(devInst, DEVPKEY_Bluetooth_Battery);
            if (battery.HasValue && battery.Value <= 100)
            {
                agg.BatteryPercent = battery.Value;
            }

            var isConnected = GetBoolProperty(devInst, DEVPKEY_Device_IsConnected);
            if (isConnected == true)
            {
                agg.IsConnected = true;
            }

            var devClass = GetStringProperty(devInst, DEVPKEY_Device_Class);
            if (!string.IsNullOrWhiteSpace(devClass))
            {
                var trimmedClass = devClass.Trim();
                agg.Classes.Add(trimmedClass);
                if (trimmedClass.Equals("Mouse", StringComparison.OrdinalIgnoreCase)) agg.MouseNodeCount++;
                else if (trimmedClass.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)) agg.KeyboardNodeCount++;
            }

            foreach (var hwId in GetStringListProperty(devInst, DEVPKEY_Device_HardwareIds))
            {
                agg.HardwareIds.Add(hwId);
            }

            // Pick best human-readable name: prefer root Bluetooth devnodes (BTHENUM\DEV_ or BTHLE\DEV_)
            var friendlyName = GetStringProperty(devInst, DEVPKEY_Device_FriendlyName)
                               ?? GetStringProperty(devInst, DEVPKEY_NAME)
                               ?? GetStringProperty(devInst, DEVPKEY_Device_DeviceDesc);

            if (!string.IsNullOrWhiteSpace(friendlyName))
            {
                var isRootBtNode = instanceId.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase)
                                   || instanceId.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase);

                if (isRootBtNode && !IsGenericName(friendlyName))
                {
                    agg.PrimaryName = friendlyName.Trim();
                }
                else if (agg.FallbackName is null && !IsGenericName(friendlyName))
                {
                    agg.FallbackName = friendlyName.Trim();
                }
            }
        }

        // Filter out containers that have neither a BluetoothAddress nor a real Bluetooth DEV_ node
        var filtered = new Dictionary<Guid, ContainerAggregate>();
        foreach (var kvp in map)
        {
            var agg = kvp.Value;
            var hasRealDevNode = agg.InstanceIds.Any(id =>
                id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase));

            if (hasRealDevNode || !string.IsNullOrWhiteSpace(agg.BluetoothAddress))
            {
                filtered[kvp.Key] = agg;
            }
        }

        return filtered;
    }

    private static async Task SupplementWithBleGattAsync(
        List<ContainerAggregate> targets,
        bool forceUncached,
        CancellationToken ct)
    {
        try
        {
            var selector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
            var bleInfos = await DeviceInformation.FindAllAsync(selector).AsTask(ct);

            foreach (var info in bleInfos)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var bleDevice = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct);
                    if (bleDevice is null) continue;

                    var macHex = bleDevice.BluetoothAddress.ToString("X12");
                    var match = targets.FirstOrDefault(t =>
                        string.Equals(t.BluetoothAddress?.Replace(":", "").Replace("-", ""), macHex, StringComparison.OrdinalIgnoreCase));

                    if (match is null) continue;

                    var cacheMode = forceUncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
                    var servicesResult = await bleDevice.GetGattServicesForUuidAsync(GattServiceUuids.Battery, cacheMode).AsTask(ct);
                    if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
                        continue;

                    using var batteryService = servicesResult.Services[0];
                    var charsResult = await batteryService.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, cacheMode).AsTask(ct);
                    if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
                        continue;

                    var readResult = await charsResult.Characteristics[0].ReadValueAsync(cacheMode).AsTask(ct);
                    if (readResult.Status == GattCommunicationStatus.Success && readResult.Value is { Length: > 0 })
                    {
                        using var reader = DataReader.FromBuffer(readResult.Value);
                        var level = reader.ReadByte();
                        if (level <= 100)
                        {
                            match.BatteryPercent = level;
                        }
                    }
                }
                catch
                {
                    // Skip unreachable BLE device cleanly
                }
            }
        }
        catch
        {
            // Ignore WinRT enumeration failures if Bluetooth radio is off
        }
    }

    private static bool IsBluetoothDeviceNode(string instanceId)
    {
        if (instanceId.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
            instanceId.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase) ||
            instanceId.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (instanceId.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase) &&
            !instanceId.Contains("MS_BTH", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsGenericName(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        return lower is "bluetooth device"
            or "hid-compliant mouse"
            or "hid-compliant consumer control device"
            or "hid-compliant system controller"
            or "hid-compliant vendor-defined device"
            or "hid keyboard device"
            or "microsoft bluetooth enumerator"
            or "microsoft bluetooth le enumerator"
            or "generic attribute profile"
            or "bluetooth low energy gatt compliant hid device"
            || lower.StartsWith("microsoft bluetooth ")
            || lower.EndsWith(" hands-free ag audio")
            || lower.EndsWith(" avrcp transport");
    }

    private static string CleanDeviceName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
        var name = rawName.Trim();
        string[] suffixes = [" Hands-Free", " Stereo", " Audio", " Avrcp Transport"];
        foreach (var suffix in suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.Length > suffix.Length + 2)
            {
                name = name[..^suffix.Length].Trim();
            }
        }
        return name;
    }

    private static DeviceCategory ClassifyDevice(string name, ContainerAggregate agg)
    {
        var lower = name.ToLowerInvariant();

        // 1. Explicit Gamepad check first
        if (agg.Classes.Contains("XboxComposite") ||
            ContainsAny(lower, "xbox", "wireless controller", "dualsense", "dualshock", "gamepad",
                "joy-con", "pro controller", "8bitdo", "gamesir", "flydigi", "vader ", "apex 4", "direwolf"))
        {
            return DeviceCategory.Gamepad;
        }

        // 2. Explicit Mouse brand/model names BEFORE PnP Keyboard class!
        //    (Gaming mice like VXE R1 SE+ / RISE+, ATK, MCHOSE, Razer, Attack Shark expose a virtual
        //     Keyboard HID endpoint for macros, which previously caused false Keyboard detection.)
        if (ContainsAny(lower,
                "mouse", "trackpad", "trackball",
                // VXE / ATK / VGN
                "vxe", "rise+", "r1 se", "r1 pro", "r1s", "mad r", "dragonfly", "vgn f1",
                "atk f1", "atk x1", "atk z1", "atk a9", "atk blazing", "atk u2",
                // MCHOSE mice
                "mchose a5", "mchose a7", "mchose l7", "mchose m7", "mchose g3", "mchose ax5", "mchose k7",
                // Attack Shark / Zaopin / Darmoshark / Ajazz / Delux / Incott / Inphic
                "attack shark", "zaopin", "darmoshark", "aj139", "aj159", "aj179", "aj199",
                "delux m800", "delux m900", "incott", "inphic", "kysona", "lamzu", "pulsar",
                "scyrox", "ninjutso", "sora", "wlmouse", "beast x", "finalmouse", "zowie",
                // Dareu / E-Dra / Rapoo mice
                "dareu a950", "dareu em", "e-dra em", "edra em", "rapoo vt", "vt9", "vt3", "vt1", "mt750", "mt760",
                // Logitech / Razer / SteelSeries / Corsair / HyperX / Apple mice
                "mx master", "mx anywhere", "mx vertical", "mx ergo", "pebble", "lift ",
                "g pro", "superlight", "g304", "g305", "g502", "g604", "g703", "g903",
                "m330", "m590", "m650", "m720",
                "viper", "deathadder", "basilisk", "orochi", "cobra", "naga",
                "aerox", "rival", "harpoon", "dark core", "katar", "pulsefire", "magic mouse"))
        {
            return DeviceCategory.Mouse;
        }

        // 3. Explicit Keyboard brand/model names BEFORE PnP Mouse class!
        //    (Custom mechanical keyboards like M71, AULA, MCHOSE, Keychron often expose a virtual Mouse HID endpoint.)
        if (ContainsAny(lower,
                "keyboard", "numpad", "keychron", "m71", "xinmeng",
                // Popular VN custom / budget wireless keyboards
                "aula f75", "aula f87", "aula f99", "aula s75", "aula win", "aula f65", "aula f108",
                "mchose g75", "mchose gx87", "mchose k99", "mchose jet", "mchose ace", "mchose mix", "mchose x75", "mchose z75",
                "dareu ek", "e-dra ek", "edra ek", "akko", "monsgeek", "royal kludge",
                "rk61", "rk68", "rk75", "rk84", "rk87", "rk96", "rk100", "rkm75",
                "ajazz ak", "ak820", "ak992", "leobog", "hi75", "hi8", "rainy75", "bridge75",
                "wobkey", "crush80", "lucky65", "weikav", "nuphy", "lofree", "hhkb", "vgn n75", "vgn s99", "atk68", "atk75",
                // Global keyboards
                "k380", "k480", "k580", "k780", "mx keys", "mx mechanical", "magic keyboard",
                "blackwidow", "huntsman", "deathstalker", "apex pro", "apex 7", "alloy"))
        {
            return DeviceCategory.Keyboard;
        }

        // 4. Explicit Speaker names
        if (ContainsAny(lower, "speaker", "soundbar", "marshall", "jbl flip", "jbl charge", "jbl go",
                "jbl clip", "jbl pulse", "jbl xtreme", "homepod", "echo ", "soundlink", "megaboom", "wonderboom", "harman"))
        {
            return DeviceCategory.Speaker;
        }

        // 5. Explicit Headphones / Earbuds names
        if (ContainsAny(lower, "airpods", "earpods", "buds", "headphone", "headset", "earphone", "earbud",
                "wh-1000", "wf-1000", "wh-ch", "linkbuds", "bose qc", "quietcomfort", "nc 700",
                "momentum", "jabra", "soundcore", "liberty", "space q", "life q", "beats", "powerbeats",
                "studio pro", "solo", "hyperx", "cloud ", "arctis", "barracuda", "blackshark", "kraken",
                "edifier", "w830", "w820", "wh950", "moondrop", "sennheiser", "shokz", "openrun",
                "freebuds", "enco", "redmi buds", "mchose v9", "mchose s9", "mchose g9", "mchose x9",
                "dareu eh", "e-dra eh", "edra eh", "havit", "fuxi", "baseus", "g435", "g535", "g733", "hs80", "virtuoso"))
        {
            return DeviceCategory.Headphones;
        }

        // 6. PnP Class fallback:
        var hasMouse = agg.Classes.Contains("Mouse");
        var hasKeyboard = agg.Classes.Contains("Keyboard");

        if (hasMouse && !hasKeyboard) return DeviceCategory.Mouse;
        if (hasKeyboard && !hasMouse) return DeviceCategory.Keyboard;
        if (hasMouse && hasKeyboard)
        {
            // Both Mouse & Keyboard HID collections present:
            // Keyboards typically expose multiple keyboard HID nodes (e.g. standard + media/macro),
            // whereas gaming mice expose 1 mouse + 1 macro keyboard node.
            return agg.KeyboardNodeCount > agg.MouseNodeCount ? DeviceCategory.Keyboard : DeviceCategory.Mouse;
        }

        // 7. Audio / Media PnP classes or HFP/A2DP Bluetooth services -> default to Headphones
        var hasAudioClass = agg.Classes.Contains("AudioEndpoint") || agg.Classes.Contains("MEDIA");
        var hasAudioService = agg.InstanceIds.Any(id =>
            id.Contains("0000111e", StringComparison.OrdinalIgnoreCase) || // HFP
            id.Contains("0000110b", StringComparison.OrdinalIgnoreCase) || // A2DP Sink
            id.Contains("00001108", StringComparison.OrdinalIgnoreCase));  // HSP

        if (hasAudioClass || hasAudioService)
        {
            return DeviceCategory.Headphones;
        }

        return DeviceCategory.Other;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<string> GetAllDeviceInstanceIds()
    {
        var result = new List<string>();
        if (CM_Get_Device_ID_List_SizeW(out var len, null, CM_GETIDLIST_FILTER_NONE) != CR_SUCCESS || len == 0)
        {
            return result;
        }

        var buffer = new char[len];
        if (CM_Get_Device_ID_ListW(null, buffer, len, CM_GETIDLIST_FILTER_NONE) != CR_SUCCESS)
        {
            return result;
        }

        var start = 0;
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] == '\0')
            {
                if (i > start)
                {
                    result.Add(new string(buffer, start, i - start));
                }
                else
                {
                    break;
                }
                start = i + 1;
            }
        }

        return result;
    }

    private static byte[]? GetRawProperty(uint devInst, in DEVPROPKEY key)
    {
        uint size = 0;
        var res = CM_Get_DevNode_PropertyW(devInst, in key, out _, null, ref size, 0);
        if (res != CR_BUFFER_SMALL || size == 0)
        {
            return null;
        }

        var buffer = new byte[size];
        res = CM_Get_DevNode_PropertyW(devInst, in key, out _, buffer, ref size, 0);
        return res == CR_SUCCESS ? buffer : null;
    }

    private static byte? GetByteProperty(uint devInst, in DEVPROPKEY key)
    {
        var data = GetRawProperty(devInst, in key);
        return data is { Length: >= 1 } ? data[0] : null;
    }

    private static bool? GetBoolProperty(uint devInst, in DEVPROPKEY key)
    {
        var data = GetRawProperty(devInst, in key);
        return data is { Length: >= 1 } ? data[0] != 0 : null;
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

    private static List<string> GetStringListProperty(uint devInst, in DEVPROPKEY key)
    {
        var list = new List<string>();
        var data = GetRawProperty(devInst, in key);
        if (data is null || data.Length < 2) return list;
        var raw = Encoding.Unicode.GetString(data);
        foreach (var part in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            list.Add(part);
        }
        return list;
    }
}
