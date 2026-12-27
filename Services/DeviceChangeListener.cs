using System.Windows.Forms;

namespace BatteryH.Services;

/// <summary>
/// Lightweight hidden native window that listens for Windows device arrival/removal
/// (WM_DEVICECHANGE) and theme changes (WM_SETTINGCHANGE) with near-zero resource usage.
/// </summary>
public sealed class DeviceChangeListener : NativeWindow, IDisposable
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private readonly Action _onDeviceChanged;
    private readonly Action _onThemeChanged;
    private bool _disposed;

    public DeviceChangeListener(Action onDeviceChanged, Action onThemeChanged)
    {
        _onDeviceChanged = onDeviceChanged;
        _onThemeChanged = onThemeChanged;
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_DEVICECHANGE)
        {
            var eventType = m.WParam.ToInt32();
            if (eventType is DBT_DEVNODES_CHANGED or DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
            {
                _onDeviceChanged();
            }
        }
        else if (m.Msg == WM_SETTINGCHANGE)
        {
            _onThemeChanged();
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
