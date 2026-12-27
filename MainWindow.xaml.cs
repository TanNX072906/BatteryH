using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using BatteryH.Models;
using BatteryH.Services;

namespace BatteryH;

public partial class MainWindow : Window
{
    private readonly App _app;
    private readonly SettingsService _settingsService;
    private List<BluetoothDeviceInfo> _allDevices = [];
    private bool _initializingControls = true;

    public MainWindow(App app, SettingsService settingsService)
    {
        InitializeComponent();
        _app = app;
        _settingsService = settingsService;
        LoadSettingsToUi();
    }

    private void LoadSettingsToUi()
    {
        _initializingControls = true;
        var s = _settingsService.Settings;

        StartWithWindowsCheckBox.IsChecked = s.StartWithWindows;
        ShowDisconnectedCheckBox.IsChecked = s.ShowDisconnectedOnTaskbar;
        LowBatteryAlertCheckBox.IsChecked = s.EnableLowBatteryNotifications;

        SelectComboByTag(ThresholdComboBox, s.LowBatteryThreshold);
        SelectComboByTag(IntervalComboBox, s.PollingIntervalSeconds);

        _initializingControls = false;
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, int value)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var tagVal) && tagVal == value)
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    public void UpdateDevices(List<BluetoothDeviceInfo> devices)
    {
        _allDevices = devices;
        ApplyFilter();
        UpdateSummary(devices);
    }

    public void UpdateSummary(IReadOnlyList<BluetoothDeviceInfo> devices)
    {
        var connected = devices.Count(d => d.IsConnected);
        var onTaskbar = devices.Count(d => d.ShowOnTaskbar && (d.IsConnected || _settingsService.Settings.ShowDisconnectedOnTaskbar));
        SummaryText.Text = $"{devices.Count} thiết bị (Bluetooth & USB)  •  {connected} đang kết nối  •  {onTaskbar} đang hiển thị trên Taskbar";
    }

    public void SetRefreshingState(bool isRefreshing)
    {
        RefreshButton.IsEnabled = !isRefreshing;
        RefreshButton.Content = isRefreshing ? "Đang quét..." : "Làm mới";
    }

    private void ApplyFilter()
    {
        IEnumerable<BluetoothDeviceInfo> filtered = _allDevices;

        if (FilterTaskbarRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.ShowOnTaskbar);
        }
        else if (FilterConnectedRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.IsConnected);
        }

        var list = filtered.ToList();
        DevicesItemsControl.ItemsSource = list;
        EmptyStatePanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = _app.RefreshDevicesAsync(forceUncachedBle: true);
    }

    private void TaskbarSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
        }
        catch
        {
            // Ignore if settings URI fails
        }
    }

    private void DeviceTaskbarToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox cb && cb.Tag is string deviceId)
        {
            var isChecked = cb.IsChecked == true;
            _app.SetDeviceTaskbarVisibility(deviceId, isChecked);

            if (FilterTaskbarRadio.IsChecked == true)
            {
                ApplyFilter();
            }
        }
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingControls) return;

        var s = _settingsService.Settings;
        _settingsService.SetStartWithWindows(StartWithWindowsCheckBox.IsChecked == true);
        s.ShowDisconnectedOnTaskbar = ShowDisconnectedCheckBox.IsChecked == true;
        s.EnableLowBatteryNotifications = LowBatteryAlertCheckBox.IsChecked == true;

        _app.ApplySettingsChanged();
        UpdateSummary(_allDevices);
    }

    private void SettingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingControls) return;

        var s = _settingsService.Settings;
        if (ThresholdComboBox.SelectedItem is ComboBoxItem tItem &&
            int.TryParse(tItem.Tag?.ToString(), out var threshold))
        {
            s.LowBatteryThreshold = threshold;
        }

        if (IntervalComboBox.SelectedItem is ComboBoxItem iItem &&
            int.TryParse(iItem.Tag?.ToString(), out var interval))
        {
            s.PollingIntervalSeconds = interval;
        }

        _app.ApplySettingsChanged();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Hide to System Tray instead of exiting so background monitoring stays alive
        e.Cancel = true;
        Hide();
    }
}
