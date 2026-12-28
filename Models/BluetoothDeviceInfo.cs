using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BatteryH.Models;

public sealed class BluetoothDeviceInfo : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private DeviceCategory _category = DeviceCategory.Other;
    private int? _batteryPercent;
    private bool _isConnected;
    private string _connectionType = "Bluetooth";
    private DateTime _lastUpdated = DateTime.Now;
    private bool _showOnTaskbar;

    public required string Id { get; init; }

    public string? BluetoothAddress { get; set; }

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public DeviceCategory Category
    {
        get => _category;
        set
        {
            if (SetField(ref _category, value))
            {
                OnPropertyChanged(nameof(CategoryDisplay));
                OnPropertyChanged(nameof(CategoryGlyph));
                OnPropertyChanged(nameof(CategoryAccentHex));
            }
        }
    }

    public int? BatteryPercent
    {
        get => _batteryPercent;
        set
        {
            if (SetField(ref _batteryPercent, value))
            {
                OnPropertyChanged(nameof(BatteryDisplay));
                OnPropertyChanged(nameof(HasBatteryInfo));
                OnPropertyChanged(nameof(BatteryLevelState));
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetField(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionStatusDisplay));
            }
        }
    }

    public string ConnectionType
    {
        get => _connectionType;
        set => SetField(ref _connectionType, value);
    }

    public DateTime LastUpdated
    {
        get => _lastUpdated;
        set => SetField(ref _lastUpdated, value);
    }

    public bool ShowOnTaskbar
    {
        get => _showOnTaskbar;
        set => SetField(ref _showOnTaskbar, value);
    }

    public string CategoryDisplay => Category.ToDisplayName();
    public string CategoryGlyph => Category.ToGlyph();
    public string CategoryAccentHex => Category switch
    {
        DeviceCategory.Headphones => "#38BDF8", // Sky Cyan
        DeviceCategory.Mouse => "#C084FC",      // Violet
        DeviceCategory.Keyboard => "#FBBF24",   // Amber Gold
        DeviceCategory.Gamepad => "#FB7185",    // Rose
        DeviceCategory.Speaker => "#2DD4BF",    // Teal
        _ => "#94A3B8"
    };
    public bool HasBatteryInfo => BatteryPercent.HasValue;
    public string BatteryDisplay => BatteryPercent.HasValue ? $"{BatteryPercent.Value}%" : "N/A";
    public string ConnectionStatusDisplay => IsConnected ? "Đang kết nối" : "Ngắt kết nối";

    public string BatteryLevelState => BatteryPercent switch
    {
        null => "Unknown",
        <= 20 => "Low",
        <= 45 => "Medium",
        _ => "High"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
