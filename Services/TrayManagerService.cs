using System.Drawing;
using System.Windows.Forms;
using BatteryH.Models;

namespace BatteryH.Services;

public sealed class TrayManagerService : IDisposable
{
    private readonly NotifyIcon _mainIcon;
    private readonly Dictionary<string, NotifyIcon> _deviceIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedLowBatteryIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SettingsService _settingsService;

    private readonly Action _onOpenManager;
    private readonly Action _onRefreshRequested;
    private readonly Action<string> _onHideDeviceFromTaskbar;
    private readonly Action _onExitRequested;

    private bool _disposed;

    public TrayManagerService(
        SettingsService settingsService,
        Action onOpenManager,
        Action onRefreshRequested,
        Action<string> onHideDeviceFromTaskbar,
        Action onExitRequested)
    {
        _settingsService = settingsService;
        _onOpenManager = onOpenManager;
        _onRefreshRequested = onRefreshRequested;
        _onHideDeviceFromTaskbar = onHideDeviceFromTaskbar;
        _onExitRequested = onExitRequested;

        _mainIcon = new NotifyIcon
        {
            Text = "BatteryH — Quản lý pin Bluetooth",
            Icon = TrayIconRenderer.CreateMainAppIcon(0),
            Visible = true,
            ContextMenuStrip = BuildMainContextMenu()
        };

        _mainIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _onOpenManager();
            }
        };
    }

    public void UpdateDevices(IReadOnlyList<BluetoothDeviceInfo> devices)
    {
        if (_disposed) return;

        var settings = _settingsService.Settings;
        var connectedCount = devices.Count(d => d.IsConnected);

        // Update main icon
        ReplaceIcon(_mainIcon, TrayIconRenderer.CreateMainAppIcon(connectedCount));
        _mainIcon.Text = BuildMainTooltip(devices);

        // Determine which devices should have their own icon on the Taskbar
        var desiredDevices = devices
            .Where(d => d.ShowOnTaskbar && (d.IsConnected || settings.ShowDisconnectedOnTaskbar))
            .ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        // Remove icons for devices no longer shown
        var toRemove = _deviceIcons.Keys.Where(id => !desiredDevices.ContainsKey(id)).ToList();
        foreach (var id in toRemove)
        {
            if (_deviceIcons.Remove(id, out var icon))
            {
                DisposeNotifyIcon(icon);
            }
        }

        // Add or update icons for active taskbar devices
        foreach (var device in desiredDevices.Values)
        {
            if (!_deviceIcons.TryGetValue(device.Id, out var notifyIcon))
            {
                notifyIcon = new NotifyIcon
                {
                    Visible = true,
                    ContextMenuStrip = BuildDeviceContextMenu(device.Id, device.Name)
                };

                notifyIcon.MouseClick += (_, e) =>
                {
                    if (e.Button == MouseButtons.Left)
                    {
                        _onOpenManager();
                    }
                };

                _deviceIcons[device.Id] = notifyIcon;
            }

            ReplaceIcon(notifyIcon, TrayIconRenderer.CreateDeviceBatteryIcon(device));
            notifyIcon.Text = BuildDeviceTooltip(device);
        }

        // Check low battery alerts
        CheckLowBatteryAlerts(devices, settings);
    }

    private void CheckLowBatteryAlerts(IReadOnlyList<BluetoothDeviceInfo> devices, AppSettings settings)
    {
        if (!settings.EnableLowBatteryNotifications) return;

        var threshold = settings.LowBatteryThreshold;
        foreach (var device in devices)
        {
            if (!device.IsConnected || !device.BatteryPercent.HasValue) continue;

            var level = device.BatteryPercent.Value;
            if (level <= threshold)
            {
                if (_notifiedLowBatteryIds.Add(device.Id))
                {
                    _mainIcon.ShowBalloonTip(
                        5000,
                        $"Pin yếu: {device.Name}",
                        $"{device.CategoryDisplay} còn {level}% pin. Hãy cắm sạc sớm.",
                        ToolTipIcon.Warning);
                }
            }
            else if (level >= threshold + 10)
            {
                // Reset notification flag once recharged above hysteresis band
                _notifiedLowBatteryIds.Remove(device.Id);
            }
        }
    }

    private ContextMenuStrip BuildMainContextMenu()
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Mở trình quản lý thiết bị");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => _onOpenManager();

        var refreshItem = new ToolStripMenuItem("Làm mới ngay");
        refreshItem.Click += (_, _) => _onRefreshRequested();

        var startupItem = new ToolStripMenuItem("Tự khởi động cùng Windows")
        {
            CheckOnClick = true,
            Checked = _settingsService.Settings.StartWithWindows
        };
        startupItem.Click += (_, _) => _settingsService.SetStartWithWindows(startupItem.Checked);

        var exitItem = new ToolStripMenuItem("Thoát BatteryH");
        exitItem.Click += (_, _) => _onExitRequested();

        menu.Opening += (_, _) =>
        {
            startupItem.Checked = _settingsService.Settings.StartWithWindows;
        };

        menu.Items.Add(openItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        return menu;
    }

    private ContextMenuStrip BuildDeviceContextMenu(string deviceId, string deviceName)
    {
        var menu = new ContextMenuStrip();

        var titleItem = new ToolStripMenuItem(deviceName) { Enabled = false };
        var openItem = new ToolStripMenuItem("Mở trình quản lý thiết bị");
        openItem.Click += (_, _) => _onOpenManager();

        var hideItem = new ToolStripMenuItem("Ẩn thiết bị này khỏi Taskbar");
        hideItem.Click += (_, _) => _onHideDeviceFromTaskbar(deviceId);

        var refreshItem = new ToolStripMenuItem("Làm mới pin");
        refreshItem.Click += (_, _) => _onRefreshRequested();

        menu.Items.Add(titleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(hideItem);

        return menu;
    }

    private static string BuildMainTooltip(IReadOnlyList<BluetoothDeviceInfo> devices)
    {
        var connected = devices.Where(d => d.IsConnected).ToList();
        if (connected.Count == 0)
        {
            return "BatteryH — Chưa có thiết bị Bluetooth kết nối";
        }

        // NotifyIcon.Text has a hard 63-character limit in WinForms (.NET 8 allows 127 on newer builds, keep <= 63 for safety)
        var summary = $"BatteryH ({connected.Count} kết nối)";
        foreach (var d in connected.Take(2))
        {
            var shortName = d.Name.Length > 14 ? d.Name[..14] + "…" : d.Name;
            var line = $"\n{shortName}: {d.BatteryDisplay}";
            if (summary.Length + line.Length <= 63)
            {
                summary += line;
            }
        }
        return summary;
    }

    private static string BuildDeviceTooltip(BluetoothDeviceInfo device)
    {
        var status = device.IsConnected ? device.BatteryDisplay : "Ngắt kết nối";
        var text = $"{device.Name}\nPin: {status} ({device.CategoryDisplay})";
        return text.Length <= 63 ? text : text[..62] + "…";
    }

    private static void ReplaceIcon(NotifyIcon notifyIcon, Icon newIcon)
    {
        var oldIcon = notifyIcon.Icon;
        notifyIcon.Icon = newIcon;
        oldIcon?.Dispose();
    }

    private static void DisposeNotifyIcon(NotifyIcon icon)
    {
        icon.Visible = false;
        var old = icon.Icon;
        icon.Icon = null;
        old?.Dispose();
        icon.ContextMenuStrip?.Dispose();
        icon.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var icon in _deviceIcons.Values)
        {
            DisposeNotifyIcon(icon);
        }
        _deviceIcons.Clear();

        DisposeNotifyIcon(_mainIcon);
    }
}
