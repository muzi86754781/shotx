using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace ShotX.Windows.Core;

public static class ScreenCapture
{
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    /// <summary>
    /// 获取当前鼠标所在的显示器 Screen
    /// </summary>
    public static Screen GetCurrentMouseScreen()
    {
        var cursorPos = System.Windows.Forms.Cursor.Position;
        return Screen.FromPoint(cursorPos) ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    /// <summary>
    /// 获取指定屏幕物理点所在显示器的 DPI 缩放比例 (例如 1.0, 1.25, 1.5, 2.0)
    /// </summary>
    public static (double scaleX, double scaleY) GetMonitorDpiScale(Rectangle bounds)
    {
        try
        {
            var pt = new POINT { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
        }

        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            return (g.DpiX / 96.0, g.DpiY / 96.0);
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    /// <summary>
    /// 截取指定物理像素矩形区域（例如当前鼠标所在显示器的全屏区域）
    /// 使用 Format32bppRgb 避免 BitBlt 从桌面 DC 复制像素时残留无效 Alpha=0 字节，
    /// 防止纯黑/极暗像素被误判为透明而在白底上出现白点。
    /// </summary>
    public static Bitmap CaptureScreen(Rectangle screenBounds)
    {
        int w = Math.Max(1, screenBounds.Width);
        int h = Math.Max(1, screenBounds.Height);
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);

        using (var g = Graphics.FromImage(bmp))
        {
            var hdcDest = g.GetHdc();
            var deskHwnd = GetDesktopWindow();
            var hdcSrc = GetWindowDC(deskHwnd);

            BitBlt(hdcDest, 0, 0, w, h, hdcSrc, screenBounds.X, screenBounds.Y, SRCCOPY | CAPTUREBLT);

            ReleaseDC(deskHwnd, hdcSrc);
            g.ReleaseHdc(hdcDest);
        }

        return bmp;
    }

    /// <summary>
    /// 截取全屏（默认截取当前鼠标所在显示器）
    /// </summary>
    public static Bitmap CaptureAllScreens(out Rectangle bounds)
    {
        var screen = GetCurrentMouseScreen();
        bounds = screen.Bounds;
        return CaptureScreen(bounds);
    }

    /// <summary>
    /// 裁剪指定矩形范围的位图
    /// </summary>
    public static Bitmap CropBitmap(Bitmap src, Rectangle rect)
    {
        var targetRect = Rectangle.Intersect(new Rectangle(0, 0, src.Width, src.Height), rect);
        if (targetRect.Width <= 0 || targetRect.Height <= 0)
        {
            return new Bitmap(1, 1, PixelFormat.Format32bppRgb);
        }

        var targetFormat = src.PixelFormat == PixelFormat.Format32bppRgb || src.PixelFormat == PixelFormat.Format24bppRgb
            ? PixelFormat.Format32bppRgb
            : PixelFormat.Format32bppArgb;

        var cropped = new Bitmap(targetRect.Width, targetRect.Height, targetFormat);
        using (var g = Graphics.FromImage(cropped))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(src, new Rectangle(0, 0, targetRect.Width, targetRect.Height), targetRect, GraphicsUnit.Pixel);
        }
        return cropped;
    }

    /// <summary>
    /// 将 GDI+ Bitmap 无损转换为 WPF 可呈现的 BitmapSource。
    /// 直接通过 LockBits 拷贝像素，避免 Bitmap.GetHbitmap() 导致的 Alpha 通道失真与浅灰底色污染。
    /// </summary>
    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        bool isOpaqueRgb = bitmap.PixelFormat == PixelFormat.Format32bppRgb
            || bitmap.PixelFormat == PixelFormat.Format24bppRgb;

        var lockFormat = isOpaqueRgb ? PixelFormat.Format32bppRgb : PixelFormat.Format32bppArgb;
        var wpfFormat = isOpaqueRgb ? PixelFormats.Bgr32 : PixelFormats.Bgra32;

        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, lockFormat);
        try
        {
            double dpiX = bitmap.HorizontalResolution > 0 ? bitmap.HorizontalResolution : 96.0;
            double dpiY = bitmap.VerticalResolution > 0 ? bitmap.VerticalResolution : 96.0;
            int bufferSize = Math.Abs(data.Stride) * bitmap.Height;

            var source = BitmapSource.Create(
                bitmap.Width,
                bitmap.Height,
                dpiX,
                dpiY,
                wpfFormat,
                null,
                data.Scan0,
                bufferSize,
                data.Stride
            );
            source.Freeze();
            return source;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// 将位图同时以 PNG 流和标准 Bitmap 格式写入剪贴板。
    /// 现代应用（浏览器、Electron、微信等）优先读取 PNG，避免 Windows CF_BITMAP/CF_DIBV5
    /// 转换时将纯黑像素误判为 Alpha=0 透明像素（白点），同时完整保留圆角和阴影透明通道。
    /// </summary>
    public static void CopyBitmapToClipboard(Bitmap bitmap)
    {
        using var pngStream = new MemoryStream();
        bitmap.Save(pngStream, ImageFormat.Png);
        pngStream.Position = 0;

        var dataObject = new System.Windows.DataObject();
        dataObject.SetData("PNG", pngStream, false);
        dataObject.SetImage(ToBitmapSource(bitmap));
        System.Windows.Clipboard.SetDataObject(dataObject, true);
    }
}
