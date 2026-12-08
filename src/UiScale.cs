using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DshLauncher;

/// <summary>
/// DPI 缩放辅助：所有 WinForms 尺寸均以 96 DPI（100% 缩放）为逻辑基准，
/// 在运行时按目标显示器的实际 DPI 换算为物理像素，确保 100% 与 125%/150% 下视觉比例一致。
/// </summary>
internal static class UiScale
{
    public const int BaseDpi = 96;

    public static int GetDpiForPoint(Point point)
    {
        try
        {
            var monitor = MonitorFromPoint(new NativePoint { X = point.X, Y = point.Y }, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                return (int)dpiX;
        }
        catch
        {
            // 回退到基准 DPI
        }
        return BaseDpi;
    }

    public static int GetDpi(Control? control = null, Point? fallbackPoint = null)
    {
        if (control is { IsHandleCreated: true, DeviceDpi: > 0 })
            return control.DeviceDpi;
        if (fallbackPoint.HasValue)
            return GetDpiForPoint(fallbackPoint.Value);
        return GetDpiForPoint(Cursor.Position);
    }

    public static int Px(int logicalPx, int dpi) =>
        (int)Math.Round(logicalPx * (dpi / (double)BaseDpi));

    public static Size Size(int logicalWidth, int logicalHeight, int dpi) =>
        new(Px(logicalWidth, dpi), Px(logicalHeight, dpi));

    public static Padding Pad(int left, int top, int right, int bottom, int dpi) =>
        new(Px(left, dpi), Px(top, dpi), Px(right, dpi), Px(bottom, dpi));

    public static Font CreateUiFont(float pointSize, FontStyle style = FontStyle.Regular)
    {
        try
        {
            using var probe = new Font("Segoe UI Variable Text", pointSize, style);
            if (string.Equals(probe.Name, "Segoe UI Variable Text", StringComparison.OrdinalIgnoreCase))
                return new Font(probe.FontFamily, pointSize, style);
        }
        catch
        {
            // Win10 回退到 Segoe UI
        }
        return new Font("Segoe UI", pointSize, style);
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
