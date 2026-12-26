using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenshotTool.Infrastructure;
using ScreenshotTool.Services;
using DColor = System.Drawing.Color;
using DFont = System.Drawing.Font;
using DFontStyle = System.Drawing.FontStyle;
using DGraphics = System.Drawing.Graphics;
using DPen = System.Drawing.Pen;
using DTextureBrush = System.Drawing.TextureBrush;
using DSmoothing = System.Drawing.Drawing2D.SmoothingMode;
using DLineCap = System.Drawing.Drawing2D.LineCap;
using DInterp = System.Drawing.Drawing2D.InterpolationMode;
using DPixelOffset = System.Drawing.Drawing2D.PixelOffsetMode;
using DPixelFormat = System.Drawing.Imaging.PixelFormat;
using MediaBrush = System.Windows.Media.Brush;
using MediaPoint = System.Windows.Point;
using MColor = System.Windows.Media.Color;
using MFontFamily = System.Windows.Media.FontFamily;
using MBrushes = System.Windows.Media.Brushes;
using MSize = System.Windows.Size;

namespace ScreenshotTool;

/// <summary>
/// 编辑器：
/// - 选区图像 1:1 显示，窗口物理位置 = 选区位置
/// - 工具条三级定位：选区下方 → 上方（上下都放不下时仍贴下方）
/// - 画笔（颜色/粗细）、橡皮（粗度可调，原图恢复）、文字（字号/颜色，可再次编辑）
/// - 文字以「对象」保存、以「合成图」呈现：显示与保存都是 _base + 文字
/// - ✓ 保存（Enter）/ ✕ 取消（Esc）
/// </summary>
public partial class EditorWindow : Window
{
    private enum Tool { Pointer, Pen, Eraser, Text }

    private enum ToolbarPlacement { Below, Above }

    private enum ResizeEdge
    {
        None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight
    }

    /// <summary>一段文字：内部是对象（可再编辑），呈现上属于图片（随图合成、保存）</summary>
    private sealed class TextItem
    {
        public string Content = "";
        public float XPx;
        public float YPx;
        public float WPx;          // 排版宽度（物理像素）
        public float FontSizePx;   // 字号（物理像素）
        public DColor Color = DColor.Black;
        public Rectangle Bounds;   // 命中区域（物理像素）
        public bool Hidden;        // 正在编辑时暂时从画面隐藏，避免和输入框重影
    }

    private const double ToolbarDip = 36;
    private const double DefaultTextWidthDip = 200;
    private static readonly int[] PenSizes = { 2, 4, 8 };
    private static readonly int[] EraserSizes = { 10, 20, 40 };
    private static readonly string[] PaletteHex =
        { "#FF0000", "#FF9800", "#FFEB3B", "#4CAF50", "#26C6DA", "#2196F3", "#9C27B0", "#000000", "#FFFFFF" };
    private static readonly string[] TextPaletteHex =
        { "#FFFFFF", "#000000", "#C62828", "#1565C0", "#F9A825", "#2E7D32" };

    /// <summary>保存成功（参数 = 文件路径）</summary>
    public event Action<string>? Saved;

    /// <summary>取消（✕ / Esc / 关闭）</summary>
    public event Action? Cancelled;

    /// <summary>范围已定、桌面可以放开了（撤掉冻结层，之后能正常操作电脑）</summary>
    public event Action? RangeSettled;

    private Bitmap _original;             // 原图副本：橡皮恢复源
    private Bitmap _base;                 // 原图 + 笔迹（不含文字）
    private Bitmap _composite;            // _base + 文字 = 显示 / 保存的最终图
    private readonly CaptureResult _capture;  // 全屏原图：未挪动时拉伸要取真实像素
    private Rectangle _imgPhys;           // 当前截图区（屏幕物理坐标）
    private readonly MonitorInfo _monitor;
    private readonly List<TextItem> _texts = new();

    private bool _rangeLocked;                  // 范围已定（点钉图或挪动过）→ 拉伸改为缩放整图
    private bool _imgMoved;                     // 窗口被拖离原位：解锁已无意义
    private bool _scaled;                       // 锁定后缩放过：再解锁会把缩放结果丢掉
    private bool _desktopReleased;              // 冻结层已撤掉：屏幕回到实时状态，范围不能再改
    private Bitmap? _dragBase;                  // 拉伸手势开始时的笔迹底片
    private Rectangle _dragRect;
    private List<(TextItem item, float x, float y)> _dragTexts = new();
    private bool _resizing;
    private ResizeEdge _resizeEdge;
    private Rectangle _resizeStart;
    private NativeMethods.POINT _resizeStartCursor;

    private WriteableBitmap? _display;
    private RowDefinition? _imgRow;
    private RowDefinition? _toolRow;
    private ToolbarPlacement _placement;
    /// <summary>工具条当前实际高度（DIP）。窄选区按钮换行后会高于 ToolbarDip。</summary>
    private double _toolbarH = ToolbarDip;
    private double _scale = 1.0;
    private bool _drawing;
    private PointF _lastPt;
    private bool _closed;
    private Tool _tool = Tool.Pointer;
    private DColor _penColor = ParseHex(App.Settings.PenColor);
    private int _penSize = App.Settings.PenThickness;
    private int _eraserSize = App.Settings.EraserThickness;

    // ---- 文字编辑状态 ----
    private TextBox? _textBox;
    private TextItem? _editingItem;
    private bool _textIsNew;
    private DColor _textColor = DColor.Black;
    private int _textSizeDip = 20;

    private static readonly MediaBrush ActiveBg = new SolidColorBrush(MColor.FromRgb(0x4A, 0x52, 0x57));
    private static readonly MediaBrush InactiveBg = MBrushes.Transparent;
    private static readonly MediaBrush ActiveFg = MBrushes.White;
    private static readonly MediaBrush InactiveFg = new SolidColorBrush(MColor.FromRgb(0xD5, 0xD8, 0xDA));

    public EditorWindow(CaptureResult capture, Rectangle physRect)
    {
        InitializeComponent();
        _capture = capture;
        _imgPhys = physRect;
        _original = CaptureService.CropSelection(capture, physRect);
        _base = (Bitmap)_original.Clone();
        _composite = (Bitmap)_original.Clone();
        _monitor = FindMonitor(physRect) ?? CaptureService.EnumerateMonitors()[0];
        _scale = _monitor.DpiScale;

        LayoutWindow();
        BuildPalette();
        BuildTextPalette();
        RefreshSizeButtons();
        UpdateToolVisual();
        Loaded += (_, _) => ClampToolbarHorizontal();
        Deactivated += (_, _) => ClosePopups();
    }

    // ================= 布局（三级定位） =================

    private void LayoutWindow()
    {
        var r = _imgPhys;
        var work = GetWorkArea(r);
        double imgW = r.Width / _scale;
        double imgH = r.Height / _scale;

        // 窄选区下按钮不缩小而是换行，工具条高度按实际内容算
        double avail = Math.Max(60, imgW - 8);
        Toolbar.MaxWidth = avail;
        Toolbar.Measure(new MSize(avail, double.PositiveInfinity));
        double toolH = Toolbar.DesiredSize.Height;
        double toolbarPhys = toolH * _scale;
        _toolbarH = toolH;

        if (work.Bottom - r.Bottom >= toolbarPhys) _placement = ToolbarPlacement.Below;
        else if (r.Top - work.Top >= toolbarPhys) _placement = ToolbarPlacement.Above;
        else _placement = ToolbarPlacement.Below; // 上下都放不下：仍贴下方（允许压任务栏），绝不遮图

        RootGrid.RowDefinitions.Clear();
        var imgRow = new RowDefinition { Height = new GridLength(imgH, GridUnitType.Pixel) };
        var toolRow = new RowDefinition { Height = new GridLength(toolH, GridUnitType.Pixel) };
        _imgRow = imgRow;
        _toolRow = toolRow;

        if (_placement == ToolbarPlacement.Below)
        {
            RootGrid.RowDefinitions.Add(imgRow);
            RootGrid.RowDefinitions.Add(toolRow);
            Grid.SetRow(ImageHost, 0);
            Grid.SetRow(Toolbar, 1);
        }
        else
        {
            RootGrid.RowDefinitions.Add(toolRow);
            RootGrid.RowDefinitions.Add(imgRow);
            Grid.SetRow(Toolbar, 0);
            Grid.SetRow(ImageHost, 1);
        }
        Toolbar.VerticalAlignment = VerticalAlignment.Center;
        _lastFlipW = -1000;   // 全量重排后重新武装工具条换行迟滞

        ImageHost.Width = imgW;
        ImageHost.Height = imgH;
        Width = imgW;
        Height = imgH + toolH;
        Left = r.X / _scale;
        Top = _placement == ToolbarPlacement.Above
            ? (r.Y - toolbarPhys) / _scale
            : r.Y / _scale;

        ClampToolbarHorizontal();
    }

    /// <summary>按当前图宽重测工具条高度并同步行高（拖拽缩放中实时调用）。
    /// 图宽贴着换行临界值时，行数会逐帧翻转导致窗口高度跳动；加 24px 迟滞抑制。</summary>
    private double _lastFlipW = -1000;   // 上次行数真正翻转时的图宽（物理 px）

    private void UpdateToolbarLayout(double imgW)
    {
        double avail = Math.Max(60, imgW - 8);
        Toolbar.MaxWidth = avail;
        Toolbar.Measure(new MSize(avail, double.PositiveInfinity));
        double toolH = Toolbar.DesiredSize.Height;

        if (Math.Abs(toolH - _toolbarH) >= 0.5)
        {
            // 行数要变：若距上次翻转点太近，说明在临界值附近抖，维持原行数
            if (Math.Abs(imgW - _lastFlipW) < 24)
            {
                Toolbar.MaxWidth = Math.Max(60, _lastFlipW - 8);
                Toolbar.Measure(new MSize(Math.Max(60, _lastFlipW - 8), double.PositiveInfinity));
                toolH = Toolbar.DesiredSize.Height;
            }
            else
            {
                _lastFlipW = imgW;
            }
        }
        else
        {
            _lastFlipW = -1000;   // 行数稳定后重新武装迟滞
        }

        _toolbarH = toolH;
        if (_toolRow is not null) _toolRow.Height = new GridLength(toolH, GridUnitType.Pixel);
    }

    /// <summary>把 WPF 的 DIP 尺寸再对齐到物理像素，消除舍入误差</summary>
    private void SnapWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int toolbarPhys = (int)Math.Round(_toolbarH * _scale);
        int y = _placement == ToolbarPlacement.Above ? _imgPhys.Y - toolbarPhys : _imgPhys.Y;
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _imgPhys.X, y,
            _imgPhys.Width, _imgPhys.Height + toolbarPhys,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        _scale = NativeMethods.GetDpiForWindow(hwnd) / 96.0;

        // 物理像素精确对齐选区（消除 DIP 舍入误差）
        int toolbarPhys = (int)Math.Round(_toolbarH * _scale);
        int x = _imgPhys.X, y = _imgPhys.Y, w = _imgPhys.Width, h = _imgPhys.Height;
        if (_placement == ToolbarPlacement.Above) y -= toolbarPhys;
        h += toolbarPhys;
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

        InitDisplay();
    }

    /// <summary>工具条水平与选区左缘对齐；右越界时左移夹取</summary>
    private void ClampToolbarHorizontal()
    {
        Toolbar.Measure(new MSize(double.PositiveInfinity, double.PositiveInfinity));
        double tw = Toolbar.DesiredSize.Width;
        double left = Math.Min(4, Math.Max(0, ImageHost.Width - tw - 4));
        Toolbar.Margin = new Thickness(left, 0, 0, 0);
    }

    // ================= 显示：_composite → WriteableBitmap =================

    private void InitDisplay()
    {
        _display = new WriteableBitmap(_composite.Width, _composite.Height, 96, 96, PixelFormats.Bgra32, null);
        EditImage.Source = _display;
        UpdateDisplay(new Rectangle(0, 0, _composite.Width, _composite.Height));
    }

    /// <summary>刷新一块区域：先用 _base 覆盖（擦掉旧文字），再叠加所有文字，最后推到屏幕</summary>
    private void UpdateDisplay(Rectangle dirty)
    {
        if (_display is null) return;
        dirty.Intersect(new Rectangle(0, 0, _composite.Width, _composite.Height));
        if (dirty.Width <= 0 || dirty.Height <= 0) return;

        using (var g = DGraphics.FromImage(_composite))
        {
            g.DrawImage(_base, dirty, dirty, GraphicsUnit.Pixel);
            var state = g.Save();
            g.SetClip(dirty);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            DrawTexts(g);
            g.Restore(state);
        }

        var bd = _composite.LockBits(dirty, ImageLockMode.ReadOnly, _composite.PixelFormat);
        try
        {
            _display.WritePixels(new Int32Rect(0, 0, dirty.Width, dirty.Height),
                bd.Scan0, Math.Abs(bd.Stride) * dirty.Height, bd.Stride, dirty.X, dirty.Y);
        }
        finally { _composite.UnlockBits(bd); }
    }

    private void ReRenderAll() =>
        UpdateDisplay(new Rectangle(0, 0, _composite.Width, _composite.Height));

    private static DFont CreateFont(float sizePx) =>
        new("Microsoft YaHei UI", Math.Max(6f, sizePx), DFontStyle.Regular, GraphicsUnit.Pixel);

    private static StringFormat CreateFormat() =>
        new() { Trimming = StringTrimming.None, FormatFlags = StringFormatFlags.LineLimit };

    private void DrawTexts(DGraphics g)
    {
        foreach (var t in _texts)
        {
            if (t.Hidden || string.IsNullOrEmpty(t.Content)) continue;
            using var font = CreateFont(t.FontSizePx);
            using var brush = new SolidBrush(t.Color);
            using var fmt = CreateFormat();
            g.DrawString(t.Content, font, brush,
                new RectangleF(t.XPx, t.YPx, t.WPx, 20000f), fmt);
        }
    }

    private void MeasureText(TextItem item)
    {
        using var g = DGraphics.FromImage(_composite);
        using var font = CreateFont(item.FontSizePx);
        using var fmt = CreateFormat();
        var size = g.MeasureString(item.Content, font, new SizeF(item.WPx, 20000f), fmt);
        item.Bounds = Rectangle.Round(new RectangleF(
            item.XPx, item.YPx, Math.Max(item.WPx, size.Width) + 4f, size.Height + 4f));
    }

    // ================= 绘制（画笔 / 橡皮） =================

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (OcrPopup.IsOpen) OcrPopup.IsOpen = false;

        if (_tool == Tool.Pointer)
        {
            // 点到已提交的文字 → 重新进入编辑（可再移动、拉伸、改内容）
            var textHit = HitTestText(ToBitmapPoint(e.GetPosition(EditImage)));
            if (textHit is not null)
            {
                BeginEditText(textHit);
                e.Handled = true;
                return;
            }

            // 边缘拖动：未挪动 → 改取景范围；挪动过 → 缩放整图
            var edge = HitTestEdge(e.GetPosition(ImageHost), ImageHost.ActualWidth, ImageHost.ActualHeight);
            if (edge != ResizeEdge.None)
            {
                BeginResize(edge);
                e.Handled = true;
                return;
            }

            var before = _imgPhys;
            try { DragMove(); } catch (InvalidOperationException) { /* 极端时序下可忽略 */ }
            SyncFromWindow();
            if (_imgPhys != before) { _imgMoved = true; _rangeLocked = true; UpdateToolVisual(); ReleaseDesktop(); }
            e.Handled = true;
            return;
        }

        if (_tool == Tool.Text)
        {
            var pt = ToBitmapPoint(e.GetPosition(EditImage));
            var hit = HitTestText(pt);
            if (hit is not null) BeginEditText(hit);
            else BeginNewText(pt);
            e.Handled = true;
            return;
        }

        _drawing = true;
        _lastPt = ToBitmapPoint(e.GetPosition(EditImage));
        EditImage.CaptureMouse();
        Stamp(_lastPt);
        e.Handled = true;
    }

    private void OnImageMouseMove(object sender, MouseEventArgs e)
    {
        if (_resizing)
        {
            UpdateResize();
            e.Handled = true;
            return;
        }

        if (!_drawing)
        {
            if (_tool == Tool.Pointer)
            {
                var edge = HitTestEdge(e.GetPosition(ImageHost),
                    ImageHost.ActualWidth, ImageHost.ActualHeight);
                if (edge != ResizeEdge.None) EditImage.Cursor = CursorFor(edge);
                else if (HitTestText(ToBitmapPoint(e.GetPosition(EditImage))) is not null)
                    EditImage.Cursor = Cursors.IBeam;
                else EditImage.Cursor = Cursors.SizeAll;
            }
            return;
        }

        var cur = ToBitmapPoint(e.GetPosition(EditImage));
        DrawSegment(_lastPt, cur);
        _lastPt = cur;
        e.Handled = true;
    }

    private void OnImageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizing)
        {
            _resizing = false;
            EditImage.ReleaseMouseCapture();
            CommitResize();
            e.Handled = true;
            return;
        }

        if (!_drawing) return;
        _drawing = false;
        EditImage.ReleaseMouseCapture();
        e.Handled = true;
    }

    // ================= 拉伸（未挪动=改取景 / 挪动过=缩放） =================

    private const double EdgeZoneDip = 7;
    private const int MinSidePx = 32;

    private static bool HasLeft(ResizeEdge e) => e is ResizeEdge.Left or ResizeEdge.TopLeft or ResizeEdge.BottomLeft;
    private static bool HasRight(ResizeEdge e) => e is ResizeEdge.Right or ResizeEdge.TopRight or ResizeEdge.BottomRight;
    private static bool HasTop(ResizeEdge e) => e is ResizeEdge.Top or ResizeEdge.TopLeft or ResizeEdge.TopRight;
    private static bool HasBottom(ResizeEdge e) => e is ResizeEdge.Bottom or ResizeEdge.BottomLeft or ResizeEdge.BottomRight;

    private static Cursor CursorFor(ResizeEdge e) => e switch
    {
        ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
        ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
        ResizeEdge.TopLeft or ResizeEdge.BottomRight => Cursors.SizeNWSE,
        ResizeEdge.TopRight or ResizeEdge.BottomLeft => Cursors.SizeNESW,
        _ => Cursors.SizeAll
    };

    private static ResizeEdge HitTestEdge(MediaPoint p, double w, double h)
    {
        if (w <= EdgeZoneDip * 2 || h <= EdgeZoneDip * 2) return ResizeEdge.None;
        bool l = p.X <= EdgeZoneDip, r = p.X >= w - EdgeZoneDip;
        bool t = p.Y <= EdgeZoneDip, b = p.Y >= h - EdgeZoneDip;

        if (l && t) return ResizeEdge.TopLeft;
        if (r && t) return ResizeEdge.TopRight;
        if (l && b) return ResizeEdge.BottomLeft;
        if (r && b) return ResizeEdge.BottomRight;
        if (l) return ResizeEdge.Left;
        if (r) return ResizeEdge.Right;
        if (t) return ResizeEdge.Top;
        if (b) return ResizeEdge.Bottom;
        return ResizeEdge.None;
    }

    private void BeginResize(ResizeEdge edge)
    {
        if (_textBox is not null) CommitText();
        ClosePopups();

        _resizing = true;
        _resizeEdge = edge;
        _resizeStart = _imgPhys;
        _dragRect = _imgPhys;
        _dragBase = (Bitmap)_base.Clone();   // 本手势的笔迹底片：拖动中反复从它重建，缩小再放大不丢笔迹
        _dragTexts = _texts.Select(t => (t, t.XPx, t.YPx)).ToList();
        NativeMethods.GetCursorPos(out _resizeStartCursor);
        EditImage.Cursor = CursorFor(edge);
        EditImage.CaptureMouse();
    }

    private void UpdateResize()
    {
        NativeMethods.GetCursorPos(out var cur);
        int dx = cur.X - _resizeStartCursor.X;
        int dy = cur.Y - _resizeStartCursor.Y;
        var start = _resizeStart;

        int left = start.Left, top = start.Top, right = start.Right, bottom = start.Bottom;
        if (HasLeft(_resizeEdge)) left += dx;
        if (HasRight(_resizeEdge)) right += dx;
        if (HasTop(_resizeEdge)) top += dy;
        if (HasBottom(_resizeEdge)) bottom += dy;

        if (_rangeLocked)
        {
            // 范围已定：没有原始屏幕内容可补，按等比缩放，锚定对边
            double fw = (double)(right - left) / start.Width;
            double fh = (double)(bottom - top) / start.Height;
            double f = Math.Max(fw, fh);
            f = Math.Max(f, (double)MinSidePx / Math.Min(start.Width, start.Height));
            int w = Math.Max(MinSidePx, (int)Math.Round(start.Width * f));
            int h = Math.Max(MinSidePx, (int)Math.Round(start.Height * f));
            left = HasLeft(_resizeEdge) ? start.Right - w : start.Left;
            top = HasTop(_resizeEdge) ? start.Bottom - h : start.Top;
            right = left + w;
            bottom = top + h;
        }
        else
        {
            if (right - left < MinSidePx)
            {
                if (HasLeft(_resizeEdge)) left = right - MinSidePx;
                else right = left + MinSidePx;
            }
            if (bottom - top < MinSidePx)
            {
                if (HasTop(_resizeEdge)) top = bottom - MinSidePx;
                else bottom = top + MinSidePx;
            }
        }

        var r = Rectangle.FromLTRB(left, top, right, bottom);
        var screen = VirtualScreen();
        r.Intersect(screen);
        if (r.Width < MinSidePx || r.Height < MinSidePx) return;

        ApplyResize(r);
    }

    /// <summary>
    /// 拖动每一帧：先改窗口几何；
    /// 未锁定范围时立刻按 1:1 重新取景（不能靠 Image 拉伸预览，否则就是“先放大再跳回来”）
    /// </summary>
    private void ApplyResize(Rectangle r)
    {
        // 先更新内容再动几何：若先 SetWindowPos，WPF/DWM 会把旧位图按新窗口尺寸
        // 错误拉伸渲染一帧，体感就是内容跳一下
        if (!_rangeLocked && _dragBase is not null)
            PreviewRecrop(_dragRect, r, _dragBase);
        LiveResize(r);
    }

    /// <summary>
    /// 拖动中的预览：只重建「显示合成图」，不碰 _base/_original（松手时再整体重建）。
    /// 画面始终是 1:1 的真实像素，不会被 Image 拉伸成放大。
    /// </summary>
    private void PreviewRecrop(Rectangle old, Rectangle target, Bitmap strokes)
    {
        int ox = old.X - target.X, oy = old.Y - target.Y;
        foreach (var (item, x, y) in _dragTexts)
        {
            item.XPx = x + ox;
            item.YPx = y + oy;
        }

        var shot = CaptureService.CropSelection(_capture, target);
        var comp = new Bitmap(target.Width, target.Height, DPixelFormat.Format32bppArgb);
        using (var g = DGraphics.FromImage(comp))
        {
            g.DrawImage(shot, new Rectangle(0, 0, target.Width, target.Height));
            g.DrawImage(strokes, ox, oy);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            DrawTexts(g);
        }
        shot.Dispose();

        _composite.Dispose();
        _composite = comp;
        PushDisplay();
    }

    /// <summary>整张 _composite 直接推到屏幕（尺寸变了就换一张 WriteableBitmap）</summary>
    private void PushDisplay()
    {
        if (_display is null || _display.PixelWidth != _composite.Width
                             || _display.PixelHeight != _composite.Height)
        {
            _display = new WriteableBitmap(_composite.Width, _composite.Height, 96, 96, PixelFormats.Bgra32, null);
            EditImage.Source = _display;
        }

        var full = new Rectangle(0, 0, _composite.Width, _composite.Height);
        var bd = _composite.LockBits(full, ImageLockMode.ReadOnly, _composite.PixelFormat);
        try
        {
            _display.WritePixels(new Int32Rect(0, 0, full.Width, full.Height),
                bd.Scan0, Math.Abs(bd.Stride) * full.Height, bd.Stride, 0, 0);
        }
        finally { _composite.UnlockBits(bd); }
    }

    /// <summary>拖动中只改窗口几何；锁定后这里同时是等比缩放的预览。
    /// 窗口几何走物理像素 SetWindowPos（SnapWindow），不用 WPF 的 DIP 属性——
    /// 200% DPI 下 DIP 舍入会让内容逐帧 ±1px 漂移，体感就是抖。</summary>
    private void LiveResize(Rectangle r)
    {
        _imgPhys = r;
        double imgW = r.Width / _scale;
        double imgH = r.Height / _scale;
        if (_imgRow is not null) _imgRow.Height = new GridLength(imgH, GridUnitType.Pixel);
        ImageHost.Width = imgW;
        ImageHost.Height = imgH;
        UpdateToolbarLayout(imgW);      // 图宽变了，工具条可能多一行 / 少一行
        UpdateLayout();                 // 强制同步布局：SetWindowPos 生效时视觉树必须已是新尺寸
        SnapWindow();                   // 物理像素直设窗口位置与尺寸，消除 DIP 舍入抖动
    }

    private void CommitResize()
    {
        ClosePopups();
        var source = _resizeStart;
        var target = _imgPhys;          // 拖动过程中已实时更新
        if (target != source)
        {
            if (_rangeLocked) ScaleBitmaps(source, target);
            else if (_dragBase is not null) RecropFromCapture(_dragRect, target, _dragBase);
        }

        _dragBase?.Dispose();
        _dragBase = null;
        _dragTexts.Clear();

        LayoutWindow();      // 尺寸变了，工具条可能换到另一侧
        SnapWindow();
        InitDisplay();
        EditImage.Cursor = Cursors.SizeAll;
    }

    /// <summary>未锁定：按屏幕坐标从原始全屏图重新取景，向外扩就是补真实像素</summary>
    private void RecropFromCapture(Rectangle old, Rectangle target, Bitmap strokes)
    {
        var newOrig = CaptureService.CropSelection(_capture, target);
        var newBase = new Bitmap(target.Width, target.Height, DPixelFormat.Format32bppArgb);
        using (var g = DGraphics.FromImage(newBase))
        {
            g.DrawImage(newOrig, new Rectangle(0, 0, target.Width, target.Height));
            // 笔迹按偏移贴回，扩出去的部分就是干净的屏幕内容
            g.DrawImage(strokes, old.X - target.X, old.Y - target.Y);
        }
        var newComp = (Bitmap)newBase.Clone();

        int ox = old.X - target.X, oy = old.Y - target.Y;
        foreach (var (item, x, y) in _dragTexts)
        {
            item.XPx = x + ox;
            item.YPx = y + oy;
        }

        _original.Dispose();
        _base.Dispose();
        _composite.Dispose();
        _original = newOrig;
        _base = newBase;
        _composite = newComp;

        foreach (var t in _texts) MeasureText(t);

        // 拖动中立即换成 1:1 的新画面，避免旧图被 Image 拉伸成“放大”
        if (_display is null || _display.PixelWidth != _composite.Width
                             || _display.PixelHeight != _composite.Height)
            InitDisplay();
        else
            UpdateDisplay(new Rectangle(0, 0, _composite.Width, _composite.Height));
    }

    /// <summary>挪动过：等比缩放整图，文字位置与字号同步缩放，仍是同一张图</summary>
    private void ScaleBitmaps(Rectangle old, Rectangle target)
    {
        _scaled = true;
        float f = target.Width / (float)Math.Max(1, old.Width);

        Bitmap Rescale(Bitmap src)
        {
            var dst = new Bitmap(target.Width, target.Height, DPixelFormat.Format32bppArgb);
            using var g = DGraphics.FromImage(dst);
            g.InterpolationMode = DInterp.HighQualityBicubic;
            g.PixelOffsetMode = DPixelOffset.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, target.Width, target.Height));
            return dst;
        }

        var newOrig = Rescale(_original);
        var newBase = Rescale(_base);
        var newComp = (Bitmap)newBase.Clone();

        foreach (var t in _texts)
        {
            t.XPx *= f;
            t.YPx *= f;
            t.WPx = Math.Max(24f, t.WPx * f);
            t.FontSizePx = Math.Max(6f, t.FontSizePx * f);
        }

        _original.Dispose();
        _base.Dispose();
        _composite.Dispose();
        _original = newOrig;
        _base = newBase;
        _composite = newComp;

        foreach (var t in _texts) MeasureText(t);
    }

    /// <summary>窗口被拖动后，用真实窗口矩形校正截图区（含工具条偏移）</summary>
    private void SyncFromWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!NativeMethods.GetWindowRect(hwnd, out var r)) return;

        int toolbarPhys = (int)Math.Round(_toolbarH * _scale);
        _imgPhys = new Rectangle(r.Left,
            _placement == ToolbarPlacement.Above ? r.Top + toolbarPhys : r.Top,
            r.Right - r.Left,
            r.Bottom - r.Top - toolbarPhys);
    }

    private static Rectangle VirtualScreen()
    {
        int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        return new Rectangle(x, y,
            NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
            NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
    }

    /// <summary>鼠标 DIP → 位图像素</summary>
    private PointF ToBitmapPoint(MediaPoint p)
    {
        double fx = _composite.Width / Math.Max(1.0, EditImage.ActualWidth);
        double fy = _composite.Height / Math.Max(1.0, EditImage.ActualHeight);
        return new PointF((float)(p.X * fx), (float)(p.Y * fy));
    }

    private TextItem? HitTestText(PointF pt)
    {
        for (int i = _texts.Count - 1; i >= 0; i--)
        {
            var t = _texts[i];
            if (!t.Hidden && t.Bounds.Contains((int)pt.X, (int)pt.Y)) return t;
        }
        return null;
    }

    private int CurrentSize => _tool == Tool.Pen ? _penSize : _eraserSize;

    private void Stamp(PointF p)
    {
        int size = CurrentSize, r = size / 2;
        var dirty = Rectangle.FromLTRB((int)p.X - r - 2, (int)p.Y - r - 2,
            (int)p.X + r + 3, (int)p.Y + r + 3);
        using var g = DGraphics.FromImage(_base);
        g.SmoothingMode = DSmoothing.AntiAlias;
        if (_tool == Tool.Pen)
        {
            using var brush = new SolidBrush(_penColor);
            g.FillEllipse(brush, p.X - r, p.Y - r, size, size);
        }
        else
        {
            using var tex = new DTextureBrush(_original);
            g.FillEllipse(tex, p.X - r, p.Y - r, size, size);
        }
        UpdateDisplay(dirty);
    }

    private void DrawSegment(PointF a, PointF b)
    {
        int size = CurrentSize, r = size / 2;
        var dirty = Rectangle.FromLTRB(
            (int)Math.Min(a.X, b.X) - r - 2, (int)Math.Min(a.Y, b.Y) - r - 2,
            (int)Math.Max(a.X, b.X) + r + 3, (int)Math.Max(a.Y, b.Y) + r + 3);
        using var g = DGraphics.FromImage(_base);
        g.SmoothingMode = DSmoothing.AntiAlias;
        if (_tool == Tool.Pen)
        {
            using var pen = new DPen(_penColor, size) { StartCap = DLineCap.Round, EndCap = DLineCap.Round };
            g.DrawLine(pen, a, b);
        }
        else
        {
            using var tex = new DTextureBrush(_original);
            using var pen = new DPen(tex, size) { StartCap = DLineCap.Round, EndCap = DLineCap.Round };
            g.DrawLine(pen, a, b);
        }
        UpdateDisplay(dirty);
    }

    // ================= 文字 =================

    /// <summary>DIP / 位图像素</summary>
    private double GetDipPerPixel() =>
        Math.Max(0.0001, EditImage.ActualWidth / Math.Max(1.0, _composite.Width));

    private void BeginNewText(PointF p)
    {
        if (_textBox is not null) CommitText();
        _textIsNew = true;
        _editingItem = null;
        _textColor = PickContrastColor(p);
        CreateTextBox("", p.X, p.Y);
    }

    private void BeginEditText(TextItem item)
    {
        if (_textBox is not null) CommitText();
        _textIsNew = false;
        _editingItem = item;
        _textColor = item.Color;
        _textSizeDip = Math.Max(8, (int)Math.Round(item.FontSizePx * GetDipPerPixel()));
        item.Hidden = true;
        ReRenderAll();
        CreateTextBox(item.Content, item.XPx, item.YPx, item.WPx);
    }

    private void CreateTextBox(string text, float xPx, float yPx, float wPx = 0)
    {
        double f = GetDipPerPixel();
        var brush = new SolidColorBrush(MColor.FromArgb(255, _textColor.R, _textColor.G, _textColor.B));
        var tb = new TextBox
        {
            Text = text,
            Width = wPx > 0 ? wPx * f : DefaultTextWidthDip,
            MinWidth = 16,
            FontFamily = new MFontFamily("Microsoft YaHei UI"),
            FontSize = _textSizeDip,
            Foreground = brush,
            CaretBrush = brush,
            SelectionBrush = new SolidColorBrush(MColor.FromArgb(0x55, _textColor.R, _textColor.G, _textColor.B)),
            Style = (Style)FindResource("TextInputStyle"),
            BorderBrush = new SolidColorBrush(MColor.FromArgb(0x8C, _textColor.R, _textColor.G, _textColor.B)),
            Background = MBrushes.Transparent,
            Padding = new Thickness(0),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };

        // 文字框：整块可拖动，四边/四角拉伸（字号同比缩放，和图一致）
        tb.PreviewMouseLeftButtonDown += OnTextDown;
        tb.PreviewMouseMove += OnTextMove;
        tb.PreviewMouseLeftButtonUp += OnTextUp;
        tb.LostMouseCapture += (_, _) =>
        {
            _tbResizing = false;
            _tbPressed = false;
            _tbMoving = false;
        };

        Canvas.SetLeft(tb, xPx * f);
        Canvas.SetTop(tb, yPx * f);
        TextCanvas.Children.Add(tb);
        _textBox = tb;
        tb.Focus();
        tb.CaretIndex = tb.Text.Length;
    }

    private void CommitText()
    {
        if (_textBox is null) return;
        var tb = _textBox;
        _textBox = null;

        double leftDip = Canvas.GetLeft(tb);
        double topDip = Canvas.GetTop(tb);
        double widthDip = tb.ActualWidth > 0 ? tb.ActualWidth : tb.Width;
        string content = tb.Text ?? "";
        TextCanvas.Children.Remove(tb);

        double f = GetDipPerPixel();
        float x = (float)(leftDip / f);
        float y = (float)(topDip / f);
        float w = (float)(widthDip / f);
        float fpx = (float)(tb.FontSize / f);

        // 空内容：直接取消，不留痕迹
        if (string.IsNullOrWhiteSpace(content))
        {
            if (_editingItem is not null) _texts.Remove(_editingItem);
            _editingItem = null;
            _textIsNew = false;
            ReRenderAll();
            return;
        }

        var item = _editingItem ?? new TextItem();
        item.Content = content;
        item.XPx = x;
        item.YPx = y;
        item.WPx = w;
        item.FontSizePx = fpx;
        item.Color = _textColor;
        item.Hidden = false;
        if (_textIsNew) _texts.Add(item);

        MeasureText(item);
        _editingItem = null;
        _textIsNew = false;
        ReRenderAll();
    }

    private void CancelText()
    {
        if (_textBox is null) return;
        var tb = _textBox;
        _textBox = null;
        TextCanvas.Children.Remove(tb);
        if (_editingItem is not null) _editingItem.Hidden = false;
        _editingItem = null;
        _textIsNew = false;
        ReRenderAll();
    }

    private DColor PickContrastColor(PointF p)
    {
        try
        {
            int x = Math.Clamp((int)p.X, 0, _base.Width - 1);
            int y = Math.Clamp((int)p.Y, 0, _base.Height - 1);
            var c = _base.GetPixel(x, y);
            int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
            return lum > 140 ? DColor.Black : DColor.White;
        }
        catch { return DColor.Black; }
    }

    // ================= 工具条交互 =================

    private void OnToolbarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            var before = _imgPhys;
            try { DragMove(); } catch (InvalidOperationException) { /* 极端时序下可忽略 */ }
            SyncFromWindow();
            if (_imgPhys != before) { _imgMoved = true; _rangeLocked = true; UpdateToolVisual(); ReleaseDesktop(); }
        }
    }

    private void OnPointerClick(object sender, RoutedEventArgs e)
    {
        _tool = Tool.Pointer;
        UpdateToolVisual();
        ClosePopups();
    }

    private void OnPenClick(object sender, RoutedEventArgs e)
    {
        _tool = Tool.Pen;
        UpdateToolVisual();
        EraserPopup.IsOpen = false;
        TextPopup.IsOpen = false;
        PenPopup.IsOpen = true;
    }

    private void OnEraserClick(object sender, RoutedEventArgs e)
    {
        _tool = Tool.Eraser;
        UpdateToolVisual();
        PenPopup.IsOpen = false;
        TextPopup.IsOpen = false;
        EraserPopup.IsOpen = true;
    }

    private void OnTextClick(object sender, RoutedEventArgs e)
    {
        _tool = Tool.Text;
        UpdateToolVisual();
        PenPopup.IsOpen = false;
        EraserPopup.IsOpen = false;
        TextPopup.IsOpen = true;
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        // 已经拖离原位或缩放过：屏幕内容对不上，只能缩放，不能回到“改取景”
        if (_imgMoved || _scaled) return;
        // 桌面已经放开：范围已定，再改就会和屏幕对不上
        if (_desktopReleased) return;
        _rangeLocked = !_rangeLocked;
        UpdateToolVisual();
        ClosePopups();
        if (_rangeLocked) ReleaseDesktop();
    }

    /// <summary>
    /// 范围定了就撤掉冻结层：桌面回到实时画面，可以正常点其他窗口；
    /// 编辑框仍置顶浮在上面。之后再想改取景范围已经没有意义，所以一并锁死。
    /// </summary>
    private void ReleaseDesktop()
    {
        if (_desktopReleased) return;
        _desktopReleased = true;
        RangeSettled?.Invoke();
    }

    private void ClosePopups()
    {
        PenPopup.IsOpen = false;
        EraserPopup.IsOpen = false;
        TextPopup.IsOpen = false;
    }

    private void UpdateToolVisual()
    {
        SetToolButton(PointerBtn, _tool == Tool.Pointer);
        SetToolButton(PenBtn, _tool == Tool.Pen);
        SetToolButton(EraserBtn, _tool == Tool.Eraser);
        SetToolButton(TextBtn, _tool == Tool.Text);
        SetToolButton(PinBtn, _rangeLocked);
        EditImage.Cursor = _tool switch
        {
            Tool.Pointer => Cursors.SizeAll,
            Tool.Text => Cursors.IBeam,
            _ => Cursors.Cross
        };
    }

    private static void SetToolButton(Button b, bool active)
    {
        b.Background = active ? ActiveBg : InactiveBg;
        b.Foreground = active ? ActiveFg : InactiveFg;
    }

    private void BuildPalette()
    {
        foreach (var hex in PaletteHex)
        {
            var b = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(4),
                Background = ParseMediaBrush(hex),
                Margin = new Thickness(3),
                Cursor = Cursors.Hand,
                Tag = hex
            };
            b.MouseLeftButtonDown += OnPaletteClick;
            ColorGrid.Children.Add(b);
        }
        RefreshPaletteHighlight();
    }

    private void BuildTextPalette()
    {
        foreach (var hex in TextPaletteHex)
        {
            var b = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                Background = ParseMediaBrush(hex),
                Margin = new Thickness(2),
                Cursor = Cursors.Hand,
                Tag = hex
            };
            b.MouseLeftButtonDown += OnTextColorClick;
            TextColorGrid.Children.Add(b);
        }
        RefreshTextColorHighlight();
    }

    private void OnPaletteClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: string hex })
        {
            _penColor = ParseHex(hex);
            _tool = Tool.Pen;
            UpdateToolVisual();
            RefreshPaletteHighlight();
            PenPopup.IsOpen = false;
        }
    }

    private void OnTextColorClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: string hex })
        {
            _textColor = ParseHex(hex);
            if (_textBox is not null)
                _textBox.Foreground = new SolidColorBrush(
                    MColor.FromArgb(255, _textColor.R, _textColor.G, _textColor.B));
            RefreshTextColorHighlight();
        }
    }

    private void RefreshPaletteHighlight()
    {
        string cur = ColorTranslatorToHex(_penColor);
        foreach (var b in ColorGrid.Children.OfType<Border>())
        {
            bool sel = b.Tag is string t && t.Equals(cur, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = sel ? MBrushes.White : null;
            b.BorderThickness = new Thickness(sel ? 2 : 0);
        }
    }

    private void RefreshTextColorHighlight()
    {
        string cur = ColorTranslatorToHex(_textColor);
        foreach (var b in TextColorGrid.Children.OfType<Border>())
        {
            bool sel = b.Tag is string t && t.Equals(cur, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = sel ? MBrushes.White : null;
            b.BorderThickness = new Thickness(sel ? 2 : 0);
        }
    }

    private void OnPenSizeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string t } && int.TryParse(t, out int v))
        {
            _penSize = v;
            RefreshSizeButtons();
        }
    }

    private void OnEraserSizeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string t } && int.TryParse(t, out int v))
        {
            _eraserSize = v;
            RefreshSizeButtons();
        }
    }

    // ================= 文字框：整块拖动 + 四边四角等比拉伸 =================

    private bool _tbResizing;          // 正在拉伸
    private bool _tbPressed;           // 按下但还没决定是“点光标”还是“拖块”
    private bool _tbMoving;            // 已开始拖动整块
    private ResizeEdge _tbEdge;        // 拉伸的是哪条边/哪个角
    private double _tbStartW;          // 手势开始时的框宽、框高、字号、左上角（DIP）
    private double _tbStartH;
    private double _tbStartFs;
    private double _tbStartL;
    private double _tbStartT;
    private MediaPoint _tbStartPt;     // 手势起点（编辑器坐标）
    private MediaPoint _tbPressPt;     // 按下点，用来判断是否已经拖动
    private double _tbMoveL, _tbMoveT; // 拖动开始时的左上角

    /// <summary>边框 5px 以内算拉伸区；小框按 1/5 收窄，保证中间留得下拖动区。</summary>
    private static ResizeEdge TextEdge(TextBox tb, MediaPoint p)
    {
        double w = tb.ActualWidth, h = tb.ActualHeight;
        if (w < 6 || h < 6) return ResizeEdge.None;
        double z = Math.Max(2.5, Math.Min(5, Math.Min(w, h) / 5));
        bool l = p.X <= z, r = p.X >= w - z, t = p.Y <= z, b = p.Y >= h - z;
        if (l && t) return ResizeEdge.TopLeft;
        if (r && t) return ResizeEdge.TopRight;
        if (l && b) return ResizeEdge.BottomLeft;
        if (r && b) return ResizeEdge.BottomRight;
        if (l) return ResizeEdge.Left;
        if (r) return ResizeEdge.Right;
        if (t) return ResizeEdge.Top;
        if (b) return ResizeEdge.Bottom;
        return ResizeEdge.None;
    }

    private static Cursor CursorForText(ResizeEdge e) => e switch
    {
        ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
        ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
        ResizeEdge.TopLeft or ResizeEdge.BottomRight => Cursors.SizeNWSE,
        ResizeEdge.TopRight or ResizeEdge.BottomLeft => Cursors.SizeNESW,
        _ => Cursors.SizeAll   // 框内按住就是拖动整块
    };

    private void OnTextDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox tb || e.ChangedButton != MouseButton.Left) return;

        var edge = TextEdge(tb, e.GetPosition(tb));
        if (edge != ResizeEdge.None)
        {
            _tbResizing = true;
            _tbEdge = edge;
            _tbStartW = tb.Width > 0 ? tb.Width : Math.Max(16, tb.ActualWidth);
            _tbStartH = Math.Max(8, tb.ActualHeight);
            _tbStartFs = tb.FontSize;
            _tbStartL = Canvas.GetLeft(tb);
            _tbStartT = Canvas.GetTop(tb);
            _tbStartPt = e.GetPosition(this);
            tb.Cursor = CursorForText(edge);
            tb.CaptureMouse();
            e.Handled = true;
            return;
        }

        // 文本区域：自己放光标，拖动超过 3px 就整块移动（不交给 TextBox 做选择）
        tb.Focus();
        int idx = tb.GetCharacterIndexFromPoint(e.GetPosition(tb), true);
        if (idx < 0) idx = tb.Text.Length;

        if (e.ClickCount >= 2)
        {
            // 双击选词：拖动整块之后，鼠标选择靠这个兜住
            int s = idx, t = idx;
            while (s > 0 && !char.IsWhiteSpace(tb.Text[s - 1])) s--;
            while (t < tb.Text.Length && !char.IsWhiteSpace(tb.Text[t])) t++;
            tb.Select(s, Math.Max(0, t - s));
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            int anchor = tb.SelectionStart;
            tb.Select(Math.Min(anchor, idx), Math.Abs(anchor - idx));
        }
        else
        {
            tb.CaretIndex = idx;
        }

        _tbPressed = true;
        _tbMoving = false;
        _tbPressPt = e.GetPosition(this);
        _tbMoveL = Canvas.GetLeft(tb);
        _tbMoveT = Canvas.GetTop(tb);
        tb.CaptureMouse();
        e.Handled = true;
    }

    private void OnTextMove(object sender, MouseEventArgs e)
    {
        if (sender is not TextBox tb) return;

        if (_tbResizing)
        {
            ApplyTextResize(tb, e.GetPosition(this));
            e.Handled = true;
            return;
        }

        if (!_tbPressed)
        {
            if (!_tbMoving) tb.Cursor = CursorForText(TextEdge(tb, e.GetPosition(tb)));
            return;
        }

        var p = e.GetPosition(this);
        if (!_tbMoving)
        {
            if (Math.Abs(p.X - _tbPressPt.X) < 2 && Math.Abs(p.Y - _tbPressPt.Y) < 2) return;
            _tbMoving = true;
            tb.Cursor = Cursors.SizeAll;
        }

        double left = _tbMoveL + (p.X - _tbPressPt.X);
        double top = _tbMoveT + (p.Y - _tbPressPt.Y);
        double maxL = Math.Max(0, TextCanvas.ActualWidth - tb.ActualWidth);
        double maxT = Math.Max(0, TextCanvas.ActualHeight - tb.ActualHeight);
        Canvas.SetLeft(tb, Math.Clamp(left, 0, maxL));
        Canvas.SetTop(tb, Math.Clamp(top, 0, maxT));
        e.Handled = true;
    }

    private void OnTextUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox tb) return;

        if (_tbResizing)
        {
            _tbResizing = false;
            tb.ReleaseMouseCapture();
            tb.Cursor = Cursors.SizeAll;
            e.Handled = true;
            return;
        }

        if (_tbPressed)
        {
            _tbPressed = false;
            _tbMoving = false;
            tb.ReleaseMouseCapture();
            tb.Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    /// <summary>
    /// 和图一样的等比缩放：拖哪条边，对边不动；宽、高、字号同一个系数。
    /// 因为排版宽度和字号同比变化，换行位置不变，文字框和整张图的比例才保持不变。
    /// </summary>
    private void ApplyTextResize(TextBox tb, MediaPoint p)
    {
        double dx = p.X - _tbStartPt.X;
        double dy = p.Y - _tbStartPt.Y;

        bool useX = HasLeft(_tbEdge) || HasRight(_tbEdge);
        bool useY = HasTop(_tbEdge) || HasBottom(_tbEdge);

        double fx = useX
            ? (HasLeft(_tbEdge) ? _tbStartW - dx : _tbStartW + dx) / Math.Max(8, _tbStartW)
            : 1;
        double fy = useY
            ? (HasTop(_tbEdge) ? _tbStartH - dy : _tbStartH + dy) / Math.Max(8, _tbStartH)
            : 1;

        // 角上取变化更大的那个轴，避免一个轴几乎没动就把比例带偏
        double f = useX && useY
            ? (Math.Abs(1 - fx) >= Math.Abs(1 - fy) ? fx : fy)
            : (useX ? fx : fy);
        f = Math.Clamp(f, 0.2, 8.0);

        double w = Math.Max(16, _tbStartW * f);
        tb.Width = w;
        tb.FontSize = Math.Max(6, _tbStartFs * f);

        // 高度是自动的（跟着字号和换行走），先让布局算出来，再按对边锚定
        tb.UpdateLayout();
        double h = tb.ActualHeight;

        // 锚定对边：拖左边就右边不动，拖上边就下边不动
        Canvas.SetLeft(tb, HasLeft(_tbEdge) ? _tbStartL + (_tbStartW - w) : _tbStartL);
        Canvas.SetTop(tb, HasTop(_tbEdge) ? _tbStartT + (_tbStartH - h) : _tbStartT);
    }

    /// <summary>文字框变宽多少，字号就放大多少（锚点保持左上）。</summary>
    private static void ApplyTextScale(TextBox tb, double startWidth, double startFont, double dx)
    {
        double scale = Math.Clamp((startWidth + dx) / Math.Max(8, startWidth), 0.25, 8.0);
        tb.Width = Math.Max(16, startWidth * scale);
        tb.FontSize = Math.Max(6, startFont * scale);
    }

    private void RefreshSizeButtons()
    {
        Highlight(new[] { PenS1, PenS2, PenS3 }, PenSizes, _penSize);
        Highlight(new[] { EraS1, EraS2, EraS3 }, EraserSizes, _eraserSize);
    }

    private static void Highlight(Button[] buttons, int[] values, int current)
    {
        for (int i = 0; i < buttons.Length && i < values.Length; i++)
        {
            bool sel = values[i] == current;
            buttons[i].Background = sel ? ActiveBg : InactiveBg;
            buttons[i].Foreground = sel ? ActiveFg : InactiveFg;
        }
    }

    // ================= 键盘 / 焦点 =================

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        // 点击输入框以外 → 提交文字（有内容保存、无内容丢弃）
        if (_textBox is not null && !_textBox.IsMouseOver) CommitText();
        ClosePopups();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (_textBox is not null)
        {
            if (e.Key == Key.Escape)
            {
                CancelText();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                CommitText();
                e.Handled = true;
                return;
            }
            return; // 其余按键交给输入框（Enter 换行、中文输入法正常）
        }

        if (e.Key == Key.Escape)
        {
            if (PenPopup.IsOpen || EraserPopup.IsOpen || TextPopup.IsOpen)
            {
                ClosePopups();
            }
            else Cancel();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Save();
            e.Handled = true;
        }
    }

    // ================= 保存 / 取消 =================

    // ================= 提取图中文字 =================

    private bool _ocrBusy;

    private async void OnOcrClick(object sender, RoutedEventArgs e)
    {
        if (_ocrBusy) return;
        if (_textBox is not null) CommitText();

        if (OcrPopup.IsOpen) { OcrPopup.IsOpen = false; return; }

        OcrPopup.IsOpen = true;
        OcrTextBox.Text = "";
        OcrCopyBtn.IsEnabled = false;

        if (!OcrService.IsAvailable)
        {
            OcrTitle.Text = "没有可用的 OCR 引擎";
            return;
        }

        _ocrBusy = true;
        OcrBtn.IsEnabled = false;
        OcrTitle.Text = "识别中…";
        var ui = Dispatcher;
        Bitmap? snap = null;

        try
        {
            snap = (Bitmap)_composite.Clone();
            var src = snap;
            string text = await Task.Run(() => OcrService.RecognizeAsync(src));

            await ui.InvokeAsync(() =>
            {
                OcrTextBox.Text = text;
                OcrCopyBtn.IsEnabled = text.Length > 0;
                OcrTitle.Text = text.Length == 0
                    ? "未识别到文字"
                    : $"识别结果 · {text.Split('\n').Length} 行";
            });
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            await ui.InvokeAsync(() =>
            {
                OcrTitle.Text = "识别失败";
                OcrTextBox.Text = msg;
            });
        }
        finally
        {
            snap?.Dispose();
            await ui.InvokeAsync(() =>
            {
                _ocrBusy = false;
                OcrBtn.IsEnabled = true;
            });
        }
    }

    private void OnOcrCopyClick(object sender, RoutedEventArgs e)
    {
        string t = OcrTextBox.Text;
        if (string.IsNullOrEmpty(t)) return;
        try
        {
            Clipboard.SetText(t);
            OcrTitle.Text = "已复制";
        }
        catch
        {
            OcrTitle.Text = "复制失败";
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => Save();

    private void OnCancelClick(object sender, RoutedEventArgs e) => Cancel();

    /// <summary>把当前合成图（含标注）复制进剪贴板，PNG + DIB 双格式兼容所有粘贴目标</summary>
    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_textBox is not null) CommitText();

        try
        {
            var data = new DataObject();

            var bs = ToBitmapSource(_composite);
            data.SetImage(bs);                       // Bitmap / DIB：老式应用都能贴
            using var png = new System.IO.MemoryStream();
            _composite.Save(png, ImageFormat.Png);
            data.SetData("PNG", png);                // PNG：无损，支持透明

            // 剪贴板被别的程序占用时会报错，重试几次
            for (int i = 0; ; i++)
            {
                try { Clipboard.SetDataObject(data, true); break; }
                catch (COMException) when (i < 4) { Thread.Sleep(60); }
            }
            FlashCopied();
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制图片失败：" + ex.Message, "截图工具",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static BitmapSource ToBitmapSource(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var d = bmp.LockBits(rect, ImageLockMode.ReadOnly, DPixelFormat.Format32bppArgb);
        try
        {
            var bs = BitmapSource.Create(bmp.Width, bmp.Height, 96, 96,
                PixelFormats.Bgra32, null, d.Scan0, Math.Abs(d.Stride) * bmp.Height, d.Stride);
            bs.Freeze();
            return bs;
        }
        finally { bmp.UnlockBits(d); }
    }

    /// <summary>复制成功的轻提示：按钮短暂变淡再恢复</summary>
    private void FlashCopied()
    {
        CopyBtn.Opacity = 0.4;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        t.Tick += (_, _) => { CopyBtn.Opacity = 1; t.Stop(); };
        t.Start();
    }

    private void Save()
    {
        if (_closed) return;
        if (_textBox is not null) CommitText();
        _closed = true;
        string path;
        try
        {
            path = CaptureService.SaveBitmapPng(_composite);
        }
        catch (Exception ex)
        {
            _closed = false;
            MessageBox.Show("保存截图失败：" + ex.Message, "截图工具",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Saved?.Invoke(path);
        Close();
    }

    private void Cancel()
    {
        if (_closed) return;
        _closed = true;
        Cancelled?.Invoke();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _composite.Dispose();
        _base.Dispose();
        _original.Dispose();
        base.OnClosed(e);
    }

    // ================= 辅助 =================

    private static MonitorInfo? FindMonitor(Rectangle r)
    {
        int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
        return CaptureService.EnumerateMonitors().FirstOrDefault(m =>
            cx >= m.PhysX && cx < m.PhysX + m.PhysW &&
            cy >= m.PhysY && cy < m.PhysY + m.PhysH);
    }

    private static NativeMethods.RECT GetWorkArea(Rectangle selection)
    {
        var pt = new NativeMethods.POINT
        {
            X = selection.X + selection.Width / 2,
            Y = selection.Y + selection.Height / 2
        };
        IntPtr hMon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (NativeMethods.GetMonitorInfo(hMon, ref mi)) return mi.rcWork;
        return new NativeMethods.RECT
        {
            Left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
            Top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
            Right = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN)
                + NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
            Bottom = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN)
                + NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN)
        };
    }

    private static DColor ParseHex(string hex)
    {
        var c = (MColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        return DColor.FromArgb(255, c.R, c.G, c.B);
    }

    private static MediaBrush ParseMediaBrush(string hex)
    {
        var c = (MColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static string ColorTranslatorToHex(DColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
