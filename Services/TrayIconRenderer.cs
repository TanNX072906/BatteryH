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
    /// Creates a crisp, instantly distinguishable high-DPI taskbar icon for each device:
    /// - Top row: Distinct color-coded vector silhouette for Headphones / Mouse / Keyboard / Gamepad / Speaker
    /// - Middle row: High-contrast bold battery percentage digits
    /// - Bottom row: Color-coded battery fill bar
    /// Caller owns the returned Icon and MUST dispose it.
    /// </summary>
    public static Icon CreateDeviceBatteryIcon(BluetoothDeviceInfo device)
    {
        var isLight = IsLightTaskbar();
        using var bmp = new Bitmap(IconSize, IconSize);
        using var g = Graphics.FromImage(bmp);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var percent = device.BatteryPercent;
        var barColor = GetBatteryColor(percent, device.IsConnected, isLight);
        var categoryColor = GetCategoryAccentColor(device.Category, device.IsConnected, isLight);
        var textColor = !device.IsConnected
            ? (isLight ? Color.FromArgb(130, 140, 155) : Color.FromArgb(148, 163, 184))
            : percent is <= 20
                ? Color.FromArgb(255, 92, 92)
                : (isLight ? Color.FromArgb(15, 23, 42) : Color.FromArgb(248, 250, 252));

        // 1. Top row (y: 1..11): Crisp mini vector device glyph with category accent color
        DrawCategoryVectorGlyph(g, device.Category, categoryColor);

        // 2. Middle row (y: 11..25): High-contrast bold battery percentage
        var text = percent.HasValue ? percent.Value.ToString() : "--";
        var fontSize = text.Length >= 3 ? 11.5f : 14f;

        using var font = new Font("Segoe UI Variable Text", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(textColor);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        var textRect = new RectangleF(-2, 11f, IconSize + 4, 15f);
        g.DrawString(text, font, textBrush, textRect, sf);

        // 3. Bottom row (y: 26..30): Full-width rounded battery progress bar
        var barBgColor = isLight ? Color.FromArgb(60, 15, 23, 42) : Color.FromArgb(65, 248, 250, 252);
        using var bgBrush = new SolidBrush(barBgColor);
        FillRoundedRectangle(g, bgBrush, new RectangleF(1.5f, 26.5f, IconSize - 3f, 4.2f), 2f);

        if (percent.HasValue && percent.Value > 0)
        {
            var fillWidth = Math.Max(4f, (IconSize - 3f) * (percent.Value / 100f));
            using var fillBrush = new SolidBrush(barColor);
            FillRoundedRectangle(g, fillBrush, new RectangleF(1.5f, 26.5f, fillWidth, 4.2f), 2f);
        }

        return BitmapToIconSafe(bmp);
    }

    private static void DrawCategoryVectorGlyph(Graphics g, DeviceCategory category, Color color)
    {
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);

        switch (category)
        {
            case DeviceCategory.Headphones:
                // Clean headphone headband arc + left/right earcups (centered x=16, y=1..10)
                g.DrawArc(pen, 9.5f, 1.5f, 13f, 11f, 180, 180);
                FillRoundedRectangle(g, brush, new RectangleF(8f, 5.5f, 3.2f, 5.2f), 1.4f);
                FillRoundedRectangle(g, brush, new RectangleF(20.8f, 5.5f, 3.2f, 5.2f), 1.4f);
                break;

            case DeviceCategory.Mouse:
                // Clean vertical mouse outline + scroll wheel notch (centered x=16, y=1..10)
                DrawRoundedRectangle(g, pen, new RectangleF(11.5f, 1.2f, 9f, 9.6f), 4.2f);
                g.DrawLine(pen, 16f, 3.0f, 16f, 5.3f);
                break;

            case DeviceCategory.Keyboard:
                // Clean keyboard chassis + 2 rows of crisp keycaps (centered x=16, y=1.5..10.5)
                DrawRoundedRectangle(g, pen, new RectangleF(6.5f, 1.8f, 19f, 8.6f), 1.8f);
                // Top key dots
                g.FillRectangle(brush, 9f, 4f, 2.2f, 1.6f);
                g.FillRectangle(brush, 12.8f, 4f, 2.2f, 1.6f);
                g.FillRectangle(brush, 16.6f, 4f, 2.2f, 1.6f);
                g.FillRectangle(brush, 20.4f, 4f, 2.2f, 1.6f);
                // Spacebar
                g.FillRectangle(brush, 11.5f, 7.1f, 9f, 1.6f);
                break;

            case DeviceCategory.Gamepad:
                // Clean controller body + D-pad/button dots
                DrawRoundedRectangle(g, pen, new RectangleF(7.5f, 2f, 17f, 8f), 3.6f);
                g.FillEllipse(brush, 10.5f, 4.7f, 2.4f, 2.4f);
                g.FillEllipse(brush, 19f, 4.7f, 2.4f, 2.4f);
                break;

            case DeviceCategory.Speaker:
                // Clean speaker cone + sound wave arc
                var cone = new[]
                {
                    new PointF(9.5f, 4.2f),
                    new PointF(13f, 4.2f),
                    new PointF(16.8f, 1.6f),
                    new PointF(16.8f, 10.2f),
                    new PointF(13f, 7.6f),
                    new PointF(9.5f, 7.6f)
                };
                g.FillPolygon(brush, cone);
                g.DrawArc(pen, 17.5f, 2.4f, 4.5f, 7f, -55, 110);
                break;

            default:
                // Clean Bluetooth rune
                g.DrawLine(pen, 15.5f, 1.5f, 15.5f, 10.2f);
                g.DrawLine(pen, 15.5f, 1.5f, 19.5f, 4.2f);
                g.DrawLine(pen, 19.5f, 4.2f, 12.2f, 8.2f);
                g.DrawLine(pen, 12.2f, 3.6f, 19.5f, 7.6f);
                g.DrawLine(pen, 19.5f, 7.6f, 15.5f, 10.2f);
                break;
        }
    }

    private static Color GetCategoryAccentColor(DeviceCategory category, bool isConnected, bool isLight)
    {
        if (!isConnected)
            return isLight ? Color.FromArgb(130, 140, 155) : Color.FromArgb(148, 163, 184);

        return category switch
        {
            DeviceCategory.Headphones => isLight ? Color.FromArgb(2, 132, 199) : Color.FromArgb(56, 189, 248),  // Sky Cyan
            DeviceCategory.Mouse => isLight ? Color.FromArgb(124, 58, 237) : Color.FromArgb(192, 132, 252),     // Violet
            DeviceCategory.Keyboard => isLight ? Color.FromArgb(217, 119, 6) : Color.FromArgb(251, 191, 36),    // Amber Gold
            DeviceCategory.Gamepad => isLight ? Color.FromArgb(225, 29, 72) : Color.FromArgb(251, 113, 133),    // Rose
            DeviceCategory.Speaker => isLight ? Color.FromArgb(13, 148, 136) : Color.FromArgb(45, 212, 191),    // Teal
            _ => isLight ? Color.FromArgb(71, 85, 105) : Color.FromArgb(148, 163, 184)
        };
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

        var strokeColor = isLight ? Color.FromArgb(15, 23, 42) : Color.White;
        var accentColor = connectedCount > 0
            ? Color.FromArgb(56, 189, 248)
            : (isLight ? Color.FromArgb(120, 120, 120) : Color.FromArgb(148, 163, 184));

        using var pen = new Pen(strokeColor, 2.2f);
        DrawRoundedRectangle(g, pen, new RectangleF(3, 7, 23, 18), 3.5f);

        using var capBrush = new SolidBrush(strokeColor);
        FillRoundedRectangle(g, capBrush, new RectangleF(27, 12, 3, 8), 1.5f);

        using var fillBrush = new SolidBrush(accentColor);
        FillRoundedRectangle(g, fillBrush, new RectangleF(6.5f, 10.5f, 16f, 11f), 2f);

        return BitmapToIconSafe(bmp);
    }

    private static Color GetBatteryColor(int? percent, bool isConnected, bool isLight)
    {
        if (!isConnected || !percent.HasValue)
            return isLight ? Color.FromArgb(130, 140, 155) : Color.FromArgb(100, 116, 139);

        return percent.Value switch
        {
            <= 20 => Color.FromArgb(239, 68, 68),   // Red
            <= 45 => Color.FromArgb(245, 158, 11),  // Amber
            _ => Color.FromArgb(34, 197, 94)        // Emerald Green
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
