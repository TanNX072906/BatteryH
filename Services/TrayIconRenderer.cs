using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using BatteryH.Models;
using Microsoft.Win32;

namespace BatteryH.Services;

public static class TrayIconRenderer
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const int IconSize = 32;

    public static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("SystemUsesLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates a crisp, high-DPI taskbar icon displaying the device battery percentage
    /// and a color-coded progress bar at the bottom.
    /// Caller owns the returned Icon and MUST dispose it.
    /// </summary>
    public static Icon CreateDeviceBatteryIcon(BluetoothDeviceInfo device)
    {
        var isLight = IsLightTaskbar();
        using var bmp = new Bitmap(IconSize, IconSize);
        using var g = Graphics.FromImage(bmp);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        var percent = device.BatteryPercent;
        var barColor = GetBatteryColor(percent, device.IsConnected, isLight);
        var textColor = !device.IsConnected
            ? (isLight ? Color.FromArgb(140, 140, 140) : Color.FromArgb(150, 150, 150))
            : percent is <= 20
                ? Color.FromArgb(255, 92, 92)
                : (isLight ? Color.FromArgb(24, 24, 24) : Color.White);

        // Top text: crisp percentage number (e.g., "85", "100", "--")
        var text = percent.HasValue ? percent.Value.ToString() : "--";
        var fontSize = text.Length >= 3 ? 12.5f : 15.5f;

        using var font = new Font("Segoe UI Variable Text", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(textColor);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        var textRect = new RectangleF(-2, 0, IconSize + 4, 23);
        g.DrawString(text, font, textBrush, textRect, sf);

        // Bottom battery bar background
        var barBgColor = isLight ? Color.FromArgb(65, 0, 0, 0) : Color.FromArgb(70, 255, 255, 255);
        using var bgBrush = new SolidBrush(barBgColor);
        var barRect = new RectangleF(2, 24, IconSize - 4, 5);
        FillRoundedRectangle(g, bgBrush, barRect, 2.5f);

        // Bottom battery bar fill
        if (percent.HasValue && percent.Value > 0)
        {
            var fillWidth = Math.Max(4f, (IconSize - 4) * (percent.Value / 100f));
            var fillRect = new RectangleF(2, 24, fillWidth, 5);
            using var fillBrush = new SolidBrush(barColor);
            FillRoundedRectangle(g, fillBrush, fillRect, 2.5f);
        }

        return BitmapToIconSafe(bmp);
    }

    /// <summary>
    /// Returns the main BatteryH app tray icon loaded from Assets/app.ico (with procedural fallback).
    /// Caller owns the returned Icon and MUST dispose it.
    /// </summary>
    public static Icon CreateMainAppIcon(int connectedCount)
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res?.Stream is not null)
            {
                using var stream = res.Stream;
                return new Icon(stream, IconSize, IconSize);
            }
        }
        catch
        {
            // Fall back to procedural icon below
        }

        var isLight = IsLightTaskbar();
        using var bmp = new Bitmap(IconSize, IconSize);
        using var g = Graphics.FromImage(bmp);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var strokeColor = isLight ? Color.FromArgb(30, 30, 30) : Color.White;
        var accentColor = connectedCount > 0
            ? Color.FromArgb(76, 194, 255)   // Windows 11 Fluent Blue
            : (isLight ? Color.FromArgb(120, 120, 120) : Color.FromArgb(160, 160, 160));

        // Battery body outline
        using var pen = new Pen(strokeColor, 2.2f);
        var bodyRect = new RectangleF(3, 7, 23, 18);
        DrawRoundedRectangle(g, pen, bodyRect, 3.5f);

        // Battery terminal cap
        using var capBrush = new SolidBrush(strokeColor);
        FillRoundedRectangle(g, capBrush, new RectangleF(27, 12, 3, 8), 1.5f);

        // Inner Bluetooth / charge fill indicator
        using var fillBrush = new SolidBrush(accentColor);
        FillRoundedRectangle(g, fillBrush, new RectangleF(6.5f, 10.5f, 16f, 11f), 2f);

        // Crisp mini 'B' or bolt mark inside
        using var markFont = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var markBrush = new SolidBrush(Color.FromArgb(18, 22, 30));
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("B", markFont, markBrush, new RectangleF(6.5f, 10f, 16f, 12f), sf);

        return BitmapToIconSafe(bmp);
    }

    private static Color GetBatteryColor(int? percent, bool isConnected, bool isLight)
    {
        if (!isConnected || !percent.HasValue)
            return isLight ? Color.FromArgb(130, 130, 130) : Color.FromArgb(140, 140, 140);

        return percent.Value switch
        {
            <= 20 => Color.FromArgb(255, 82, 82),   // Red
            <= 45 => Color.FromArgb(255, 193, 7),   // Amber
            _ => Color.FromArgb(52, 211, 153)       // Emerald Green
        };
    }

    private static Icon BitmapToIconSafe(Bitmap bmp)
    {
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void FillRoundedRectangle(Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = CreateRoundedRectPath(rect, radius);
        g.FillPath(brush, path);
    }

    private static void DrawRoundedRectangle(Graphics g, Pen pen, RectangleF rect, float radius)
    {
        using var path = CreateRoundedRectPath(rect, radius);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (d > rect.Width) d = rect.Width;
        if (d > rect.Height) d = rect.Height;

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
