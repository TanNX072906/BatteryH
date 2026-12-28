using System.Runtime.InteropServices;
using BatteryH.Models;

namespace BatteryH.Services;

/// <summary>
/// Reads battery levels for Xbox Wireless Controllers &amp; XInput-compatible wireless gamepads
/// (e.g., Xbox Series/One, Flydigi, GameSir, 8BitDo, Dareu in XInput mode) using native xinput1_4.dll.
/// Zero overhead when no controller is connected.
/// </summary>
public sealed class GamepadBatteryService
{
    private const byte BATTERY_DEVTYPE_GAMEPAD = 0x00;
    private const byte BATTERY_TYPE_DISCONNECTED = 0x00;
    private const byte BATTERY_TYPE_WIRED = 0x01;
    private const byte BATTERY_LEVEL_EMPTY = 0x00;
    private const byte BATTERY_LEVEL_LOW = 0x01;
    private const byte BATTERY_LEVEL_MEDIUM = 0x02;
    private const byte BATTERY_LEVEL_FULL = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_BATTERY_INFORMATION
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
    private static extern uint XInputGetBatteryInformation(
        uint dwUserIndex,
        byte devType,
        out XINPUT_BATTERY_INFORMATION pBatteryInformation);

    public Task<List<BluetoothDeviceInfo>> QueryXInputGamepadsAsync(AppSettings settings, CancellationToken ct = default)
    {
        return Task.Run(() => QuerySync(settings, ct), ct);
    }

    private static List<BluetoothDeviceInfo> QuerySync(AppSettings settings, CancellationToken ct)
    {
        var list = new List<BluetoothDeviceInfo>();
        var now = DateTime.Now;

        for (uint idx = 0; idx < 4; idx++)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                if (XInputGetBatteryInformation(idx, BATTERY_DEVTYPE_GAMEPAD, out var info) != 0)
                    continue;

                if (info.BatteryType == BATTERY_TYPE_DISCONNECTED || info.BatteryType == BATTERY_TYPE_WIRED)
                    continue;

                int? percent = info.BatteryLevel switch
                {
                    BATTERY_LEVEL_EMPTY => 5,
                    BATTERY_LEVEL_LOW => 25,
                    BATTERY_LEVEL_MEDIUM => 65,
                    BATTERY_LEVEL_FULL => 100,
                    _ => null
                };

                var id = $"XINPUT_GAMEPAD_{idx}";
                list.Add(new BluetoothDeviceInfo
                {
                    Id = id,
                    Name = idx == 0 ? "Xbox / XInput Controller" : $"Xbox / XInput Controller #{idx + 1}",
                    Category = DeviceCategory.Gamepad,
                    BatteryPercent = percent,
                    IsConnected = true,
                    ConnectionType = "XInput Wireless",
                    LastUpdated = now,
                    ShowOnTaskbar = settings.ShouldShowOnTaskbar(id, DeviceCategory.Gamepad)
                });
            }
            catch
            {
                // xinput1_4.dll unavailable or controller unreachable
                break;
            }
        }

        return list;
    }
}
