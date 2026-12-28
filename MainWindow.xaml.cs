using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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

        NavAllCountText.Text = devices.Count.ToString();
        NavTaskbarCountText.Text = onTaskbar.ToString();

        KpiConnectedText.Text = connected.ToString();
        KpiTaskbarText.Text = onTaskbar.ToString();

        var lowest = devices
            .Where(d => d.IsConnected && d.BatteryPercent.HasValue)
            .OrderBy(d => d.BatteryPercent!.Value)
            .FirstOrDefault();

        if (lowest is not null)
        {
            var pct = lowest.BatteryPercent!.Value;
            KpiLowestBatteryText.Text = $"{pct}%";
            KpiLowestDeviceText.Text = lowest.Name;
            KpiLowestBatteryText.Foreground = pct switch
            {
                <= 20 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)),
                <= 45 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94))
            };
        }
        else
        {
            KpiLowestBatteryText.Text = "--";
            KpiLowestDeviceText.Text = "Chưa có dữ liệu";
            KpiLowestBatteryText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
        }
    }

    public void SetRefreshingState(bool isRefreshing)
    {
        RefreshButton.IsEnabled = !isRefreshing;
        RefreshButtonText.Text = isRefreshing ? "Đang quét..." : "Làm mới ngay";
    }

    private void Navigation_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        if (NavSettingsRadio.IsChecked == true)
        {
            DevicesViewGrid.Visibility = Visibility.Collapsed;
            SettingsViewScroll.Visibility = Visibility.Visible;
            return;
        }

        SettingsViewScroll.Visibility = Visibility.Collapsed;
        DevicesViewGrid.Visibility = Visibility.Visible;

        if (NavTaskbarRadio.IsChecked == true)
        {
            PageTitleText.Text = "Thiết bị đang hiển thị trên Taskbar";
            PageSubtitleText.Text = "Danh sách các thiết bị được ghim icon % pin trên thanh Taskbar";
        }
        else
        {
            PageTitleText.Text = "Tất cả thiết bị không dây";
            PageSubtitleText.Text = "Nhấn vào biểu tượng thiết bị để đổi loại icon • Gạt công tắc để bật/tắt trên thanh Taskbar";
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        IEnumerable<BluetoothDeviceInfo> filtered = _allDevices;

        if (NavTaskbarRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.ShowOnTaskbar);
        }

        if (FilterOnlineRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.IsConnected);
        }
        else if (FilterHeadphonesRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.Category == DeviceCategory.Headphones);
        }
        else if (FilterMouseRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.Category == DeviceCategory.Mouse);
        }
        else if (FilterKeyboardRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.Category == DeviceCategory.Keyboard);
        }
        else if (FilterGamepadRadio.IsChecked == true)
        {
            filtered = filtered.Where(d => d.Category == DeviceCategory.Gamepad);
        }

        var query = SearchTextBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(d =>
                d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.CategoryDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.ConnectionType.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        DevicesItemsControl.ItemsSource = list;
        EmptyStatePanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholderText.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyFilter();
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

    private void CategoryBadge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string deviceId)
        {
            _app.CycleDeviceCategory(deviceId);
        }
    }

    private void DeviceTaskbarToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox cb && cb.Tag is string deviceId)
        {
            var isChecked = cb.IsChecked == true;
            _app.SetDeviceTaskbarVisibility(deviceId, isChecked);

            if (NavTaskbarRadio.IsChecked == true)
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
