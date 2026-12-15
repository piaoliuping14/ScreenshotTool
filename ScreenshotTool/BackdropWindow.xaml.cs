using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenshotTool.Infrastructure;
using ScreenshotTool.Services;
using DPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace ScreenshotTool;

/// <summary>
/// 冻结层：编辑期间把截图时的整屏画面铺满屏幕并压暗。
/// - WS_EX_NOACTIVATE + WM_MOUSEACTIVATE 拦截：不抢焦点，编辑器不会失活
/// - 铺满的矩形吃掉点击：下层桌面不会因为误点而变化，取景范围也就不会对不上
/// </summary>
public partial class BackdropWindow : Window
{
    private readonly CaptureResult _capture;
    private readonly double _scale;
    private HwndSource? _source;

    public BackdropWindow(CaptureResult capture, MonitorInfo monitor)
    {
        InitializeComponent();
        _capture = capture;
        _scale = monitor.DpiScale <= 0 ? 1.0 : monitor.DpiScale;

        Shot.Source = ToSource(capture.FullBitmap);
        Width = capture.VirtualW / _scale;
        Height = capture.VirtualH / _scale;
        Left = capture.VirtualX / _scale;
        Top = capture.VirtualY / _scale;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST,
            _capture.VirtualX, _capture.VirtualY,
            _capture.VirtualW, _capture.VirtualH,
            NativeMethods.SWP_NOACTIVATE);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    private static BitmapSource ToSource(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, DPixelFormat.Format32bppArgb);
        try
        {
            var src = BitmapSource.Create(bmp.Width, bmp.Height, 96, 96, PixelFormats.Bgra32, null,
                data.Scan0, Math.Abs(data.Stride) * bmp.Height, data.Stride);
            src.Freeze();
            return src;
        }
        finally { bmp.UnlockBits(data); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _source?.RemoveHook(WndProc);
        base.OnClosed(e);
    }
}
