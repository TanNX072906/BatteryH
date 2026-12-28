using System.Windows;
using System.Windows.Threading;
using BatteryH.Models;
using BatteryH.Services;

namespace BatteryH;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\BatteryH_SingleInstance_Mutex";
    private const string ShowEventName = "Global\\BatteryH_ShowWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _ipcCts;

    private SettingsService _settingsService = null!;
    private BluetoothBatteryService _batteryService = null!;
    private UsbReceiverBatteryService _usbReceiverService = null!;
    private GamepadBatteryService _gamepadService = null!;
    private UpdateService _updateService = null!;
    private TrayManagerService _trayManager = null!;
    private DeviceChangeListener _deviceChangeListener = null!;

    private DispatcherTimer _pollTimer = null!;
    private DispatcherTimer _debounceTimer = null!;
    private DispatcherTimer _updateCheckTimer = null!;

    private MainWindow? _mainWindow;
    private List<BluetoothDeviceInfo> _currentDevices = [];
    private UpdateCheckResult? _latestUpdateResult;
    private int _isRefreshing;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Diagnostic mode: write detected devices & errors to diag.txt and exit
        if (e.Args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase)))
        {
            RunDiagnosticsAndExit();
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            // Signal the running instance to open the manager window, then exit
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowEventName);
                evt.Set();
            }
            catch
            {
                // Ignore if event not ready
            }
            Shutdown();
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _ipcCts = new CancellationTokenSource();
        StartShowWindowListener(_ipcCts.Token);

        _settingsService = new SettingsService();
        _batteryService = new BluetoothBatteryService();
        _usbReceiverService = new UsbReceiverBatteryService();
        _gamepadService = new GamepadBatteryService();
        _updateService = new UpdateService();

        _trayManager = new TrayManagerService(
            _settingsService,
            onOpenManager: ShowManagerWindow,
            onRefreshRequested: () => _ = RefreshDevicesAsync(forceUncachedBle: true),
            onHideDeviceFromTaskbar: HideDeviceFromTaskbar,
            onExitRequested: ExitApplication);

        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            _ = RefreshDevicesAsync(forceUncachedBle: false);
        };

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(_settingsService.Settings.PollingIntervalSeconds)
        };
        _pollTimer.Tick += (_, _) => _ = RefreshDevicesAsync(forceUncachedBle: false);
        _pollTimer.Start();

        // Check GitHub release version once every 24 hours (check only, NEVER auto-download/install)
        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
        _updateCheckTimer.Tick += (_, _) => _ = CheckForUpdateAsync();
        _updateCheckTimer.Start();

        _deviceChangeListener = new DeviceChangeListener(
            onDeviceChanged: () => Dispatcher.BeginInvoke(ScheduleDebouncedRefresh),
            onThemeChanged: () => Dispatcher.BeginInvoke(() => _trayManager.UpdateDevices(_currentDevices)));

        // Start minimized when launched via Windows auto-start (--minimized),
        // otherwise open the Manager window on first manual launch.
        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowManagerWindow();
        }

        _ = RefreshDevicesAsync(forceUncachedBle: false);
        _ = DelayedStartupUpdateCheckAsync();
    }

    private async Task DelayedStartupUpdateCheckAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        await CheckForUpdateAsync();
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync()
    {
        var result = await _updateService.CheckForUpdateAsync();
        _latestUpdateResult = result;
        _mainWindow?.ApplyUpdateStatus(result);
        return result;
    }

    public async Task DownloadAndRunUpdateAsync(UpdateCheckResult update, IProgress<double> progress, CancellationToken ct)
    {
        var installerPath = await _updateService.DownloadInstallerAsync(update, progress, ct);
        UpdateService.LaunchInstallerForUpgrade(installerPath);
        ExitApplication();
    }

    private void StartShowWindowListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_showWindowEvent?.WaitOne(500) == true)
                    {
                        Dispatcher.BeginInvoke(ShowManagerWindow);
                    }
                }
                catch
                {
                    break;
                }
            }
        }, ct);
    }

    private void ScheduleDebouncedRefresh()
    {
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public async Task RefreshDevicesAsync(bool forceUncachedBle)
    {
        if (Interlocked.Exchange(ref _isRefreshing, 1) == 1)
            return;

        try
        {
            _mainWindow?.SetRefreshingState(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var btTask = _batteryService.QueryDevicesAsync(_settingsService.Settings, forceUncachedBle, cts.Token);
            var usbTask = _usbReceiverService.QueryUsbReceiversAsync(_settingsService.Settings, cts.Token);
            var gamepadTask = _gamepadService.QueryXInputGamepadsAsync(_settingsService.Settings, cts.Token);

            var btDevices = await SafeAwait(btTask);
            var usbDevices = await SafeAwait(usbTask);
            var xinputGamepads = await SafeAwait(gamepadTask);

            // Merge XInput battery into any connected Bluetooth Xbox/Gamepad entry to avoid duplicates
            var extraGamepads = new List<BluetoothDeviceInfo>();
            foreach (var gp in xinputGamepads)
            {
                var btGamepad = btDevices.FirstOrDefault(d => d.Category == DeviceCategory.Gamepad && d.IsConnected && !d.HasBatteryInfo);
                if (btGamepad is not null)
                {
                    btGamepad.BatteryPercent = gp.BatteryPercent;
                }
                else
                {
                    extraGamepads.Add(gp);
                }
            }

            var combined = btDevices
                .Concat(usbDevices)
                .Concat(extraGamepads)
                .ToList();

            // Apply any user-defined category overrides and re-evaluate taskbar default
            foreach (var d in combined)
            {
                if (_settingsService.Settings.DeviceCategoryOverrides.TryGetValue(d.Id, out var customCat))
                {
                    d.Category = customCat;
                    d.ShowOnTaskbar = _settingsService.Settings.ShouldShowOnTaskbar(d.Id, customCat);
                }
            }

            combined = combined
                .OrderByDescending(d => d.IsConnected)
                .ThenByDescending(d => d.HasBatteryInfo)
                .ThenByDescending(d => d.ShowOnTaskbar)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            _currentDevices = combined;

            _trayManager.UpdateDevices(_currentDevices);
            _mainWindow?.UpdateDevices(_currentDevices);
        }
        catch
        {
            // Keep running resiliently on any transient OS/Bluetooth error
        }
        finally
        {
            _mainWindow?.SetRefreshingState(false);
            Interlocked.Exchange(ref _isRefreshing, 0);
        }
    }

    public void SetDeviceTaskbarVisibility(string deviceId, bool showOnTaskbar)
    {
        _settingsService.Settings.DeviceTaskbarOverrides[deviceId] = showOnTaskbar;
        _settingsService.Save();

        var match = _currentDevices.FirstOrDefault(d => d.Id.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            match.ShowOnTaskbar = showOnTaskbar;
        }

        _trayManager.UpdateDevices(_currentDevices);
        _mainWindow?.UpdateSummary(_currentDevices);
    }

    public void CycleDeviceCategory(string deviceId)
    {
        var match = _currentDevices.FirstOrDefault(d => d.Id.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        if (match is null) return;

        var order = new[]
        {
            DeviceCategory.Headphones,
            DeviceCategory.Mouse,
            DeviceCategory.Keyboard,
            DeviceCategory.Gamepad,
            DeviceCategory.Speaker,
            DeviceCategory.Other
        };
        var nextIdx = (Array.IndexOf(order, match.Category) + 1) % order.Length;
        var nextCat = order[nextIdx];

        match.Category = nextCat;
        _settingsService.Settings.DeviceCategoryOverrides[deviceId] = nextCat;
        _settingsService.Save();

        _trayManager.UpdateDevices(_currentDevices);
        _mainWindow?.UpdateDevices(_currentDevices);
    }

    public void ApplySettingsChanged()
    {
        _settingsService.Save();
        _pollTimer.Interval = TimeSpan.FromSeconds(_settingsService.Settings.PollingIntervalSeconds);
        _trayManager.UpdateDevices(_currentDevices);
    }

    private void HideDeviceFromTaskbar(string deviceId)
    {
        Dispatcher.BeginInvoke(() => SetDeviceTaskbarVisibility(deviceId, false));
    }

    private void ShowManagerWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(this, _settingsService);
            _mainWindow.UpdateDevices(_currentDevices);
            if (_latestUpdateResult is not null)
            {
                _mainWindow.ApplyUpdateStatus(_latestUpdateResult);
            }
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();

        _ = RefreshDevicesAsync(forceUncachedBle: false);
    }

    private static async Task<List<BluetoothDeviceInfo>> SafeAwait(Task<List<BluetoothDeviceInfo>> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            return [];
        }
    }

    private async void RunDiagnosticsAndExit()
    {
        var logPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "BatteryH", "diag.txt");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(logPath)!);
        var sb = new System.Text.StringBuilder();
        try
        {
            var settingsSvc = new SettingsService();
            var btSvc = new BluetoothBatteryService();
            var usbSvc = new UsbReceiverBatteryService();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var bt = await btSvc.QueryDevicesAsync(settingsSvc.Settings, forceUncachedBle: true, cts.Token);
            sb.AppendLine($"=== Bluetooth ({bt.Count}) ===");
            foreach (var d in bt)
            {
                sb.AppendLine($"  [{d.Category}] {d.Name} | Conn={d.IsConnected} | Bat={d.BatteryDisplay} | Taskbar={d.ShowOnTaskbar} | Type={d.ConnectionType} | Id={d.Id}");
            }

            var usb = await usbSvc.QueryUsbReceiversAsync(settingsSvc.Settings, cts.Token);
            sb.AppendLine($"=== USB Receivers ({usb.Count}) ===");
            foreach (var d in usb)
            {
                sb.AppendLine($"  [{d.Category}] {d.Name} | Conn={d.IsConnected} | Bat={d.BatteryDisplay} | Taskbar={d.ShowOnTaskbar} | Type={d.ConnectionType} | Id={d.Id}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("EXCEPTION: " + ex);
        }

        System.IO.File.WriteAllText(logPath, sb.ToString());
        Shutdown();
    }

    public void ExitApplication()
    {
        _pollTimer?.Stop();
        _debounceTimer?.Stop();
        _updateCheckTimer?.Stop();
        _ipcCts?.Cancel();
        _deviceChangeListener?.Dispose();
        _trayManager?.Dispose();
        _showWindowEvent?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
