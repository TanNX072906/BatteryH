namespace BatteryH.Models;

public enum DeviceCategory
{
    Headphones,
    Mouse,
    Keyboard,
    Gamepad,
    Speaker,
    Other
}

public static class DeviceCategoryExtensions
{
    public static bool IsBasicTaskbarDevice(this DeviceCategory category) =>
        category is DeviceCategory.Headphones or DeviceCategory.Mouse or DeviceCategory.Keyboard;

    public static string ToDisplayName(this DeviceCategory category) => category switch
    {
        DeviceCategory.Headphones => "Tai nghe",
        DeviceCategory.Mouse => "Chuột",
        DeviceCategory.Keyboard => "Bàn phím",
        DeviceCategory.Gamepad => "Tay cầm",
        DeviceCategory.Speaker => "Loa",
        _ => "Thiết bị khác"
    };

    public static string ToGlyph(this DeviceCategory category) => category switch
    {
        DeviceCategory.Headphones => "\uE7F6", // Headphone (Segoe Fluent/MDL2)
        DeviceCategory.Mouse => "\uE962",      // Mouse
        DeviceCategory.Keyboard => "\uE765",   // KeyboardClassic
        DeviceCategory.Gamepad => "\uE7FC",    // Game
        DeviceCategory.Speaker => "\uE7F5",    // Speakers
        _ => "\uE702"                          // Bluetooth
    };

    public static string ToShortTag(this DeviceCategory category) => category switch
    {
        DeviceCategory.Headphones => "HP",
        DeviceCategory.Mouse => "MS",
        DeviceCategory.Keyboard => "KB",
        DeviceCategory.Gamepad => "GP",
        DeviceCategory.Speaker => "SP",
        _ => "BT"
    };
}
