namespace BatteryH.Models;

public sealed class AppSettings
{
    /// <summary>
    /// Per-device explicit override for showing on the taskbar.
    /// If a device ID is not present, defaults to Category.IsBasicTaskbarDevice()
    /// (Headphones, Mouse, Keyboard = true; others = false).
    /// </summary>
    public Dictionary<string, bool> DeviceTaskbarOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-device explicit category override (lets users manually correct category if needed).
    /// </summary>
    public Dictionary<string, DeviceCategory> DeviceCategoryOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int LowBatteryThreshold { get; set; } = 20;

    public bool EnableLowBatteryNotifications { get; set; } = true;

    public int PollingIntervalSeconds { get; set; } = 180;

    public bool ShowDisconnectedOnTaskbar { get; set; } = false;

    public bool StartWithWindows { get; set; } = false;

    public bool ShouldShowOnTaskbar(string deviceId, DeviceCategory category)
    {
        if (DeviceTaskbarOverrides.TryGetValue(deviceId, out var explicitValue))
        {
            return explicitValue;
        }
        return category.IsBasicTaskbarDevice();
    }
}
