using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenshotTool.Services;

/// <summary>
/// 识别前把"框、表格线"这类又长又细的直条抹掉。
/// 视频里的高亮框会压在文字上，两个引擎都会把它当成一根横线把整行吃掉；
/// 这里按"每行的背景色"判断哪些像素是笔画，再把长条清成背景。
/// 文字笔画短（几十像素以内），不会被当成线。
/// </summary>
internal static class ImageCleanup
{
    public static Bitmap RemoveFrames(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        if (src.HorizontalResolution > 0) dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using (var g = Graphics.FromImage(dst)) g.DrawImage(src, 0, 0, w, h);

        var data = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        int stride = data.Stride;
        var buf = new byte[stride * h];
        Marshal.Copy(data.Scan0, buf, 0, buf.Length);

        // 每一行 / 每一列各自的背景色（视频截图有渐变，全局背景色靠不住）
        var rowBg = RowColors(buf, stride, w, h);
        var colBg = ColColors(buf, stride, w, h);

        int minLenH = Math.Max(40, w / 12);
        int minLenV = Math.Max(40, h / 12);
        int maxThick = Math.Max(8, Math.Min(w, h) / 60);

        var mask = new bool[w * h];

        // 1) 横向长条
        for (int y = 0; y < h; y++)
        {
            var (br, bg, bb) = rowBg[y];
            int x = 0;
            while (x < w)
            {
                int o = y * stride + x * 4;
                if (Near(buf[o + 2], buf[o + 1], buf[o], br, bg, bb, 20)) { x++; continue; }

                int x2 = x + 1;
                while (x2 < w)
                {
                    int o2 = y * stride + x2 * 4;
                    if (Near(buf[o2 + 2], buf[o2 + 1], buf[o2], br, bg, bb, 20)) break;
                    x2++;
                }
                if (x2 - x >= minLenH)
                    for (int i = x; i < x2; i++) mask[y * w + i] = true;
                x = x2;
            }
        }
        DropThick(ref mask, w, h, vertical: true, maxThick);

        // 2) 纵向长条
        var vmask = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            var (br, bg, bb) = colBg[x];
            int y = 0;
            while (y < h)
            {
                int o = y * stride + x * 4;
                if (Near(buf[o + 2], buf[o + 1], buf[o], br, bg, bb, 20)) { y++; continue; }

                int y2 = y + 1;
                while (y2 < h)
                {
                    int o2 = y2 * stride + x * 4;
                    if (Near(buf[o2 + 2], buf[o2 + 1], buf[o2], br, bg, bb, 20)) break;
                    y2++;
                }
                if (y2 - y >= minLenV)
                    for (int i = y; i < y2; i++) vmask[i * w + x] = true;
                y = y2;
            }
        }
        DropThick(ref vmask, w, h, vertical: false, maxThick);

        // 3) 抹成该行背景色（先把边缘扩 2px，吃掉抗锯齿的浅色残影）
        var eraser = new bool[w * h];
        for (int i = 0; i < eraser.Length; i++) eraser[i] = mask[i] || vmask[i];
        Dilate(eraser, w, h, 2);

        int cleared = 0;
        for (int y = 0; y < h; y++)
        {
            var (br, bg, bb) = rowBg[y];
            for (int x = 0; x < w; x++)
            {
                if (!eraser[y * w + x]) continue;
                int o = y * stride + x * 4;
                buf[o] = bb; buf[o + 1] = bg; buf[o + 2] = br; buf[o + 3] = 255;
                cleared++;
            }
        }

        Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        dst.UnlockBits(data);

        if (cleared < 200) { dst.Dispose(); return new Bitmap(src); }
        return dst;
    }

    /// <summary>横条看纵向厚度、竖条看横向厚度：太厚的是色块/面板，不是线。</summary>
    private static void Dilate(bool[] m, int w, int h, int r)
    {
        var tmp = new bool[m.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (!m[y * w + x]) continue;
                int x1 = Math.Max(0, x - r), x2 = Math.Min(w - 1, x + r);
                for (int i = x1; i <= x2; i++) tmp[y * w + i] = true;
            }
        for (int x = 0; x < w; x++)
            for (int y = 0; y < h; y++)
            {
                if (!tmp[y * w + x]) continue;
                int y1 = Math.Max(0, y - r), y2 = Math.Min(h - 1, y + r);
                for (int i = y1; i <= y2; i++) m[i * w + x] = true;
            }
    }

    private static void DropThick(ref bool[] mask, int w, int h, bool vertical, int maxThick)
    {
        if (vertical)
        {
            for (int x = 0; x < w; x++)
            {
                int y = 0;
                while (y < h)
                {
                    if (!mask[y * w + x]) { y++; continue; }
                    int y2 = y;
                    while (y2 < h && mask[y2 * w + x]) y2++;
                    if (y2 - y > maxThick)
                        for (int i = y; i < y2; i++) mask[i * w + x] = false;
                    y = y2;
                }
            }
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                int x = 0;
                while (x < w)
                {
                    if (!mask[y * w + x]) { x++; continue; }
                    int x2 = x;
                    while (x2 < w && mask[y * w + x2]) x2++;
                    if (x2 - x > maxThick)
                        for (int i = x; i < x2; i++) mask[y * w + i] = false;
                    x = x2;
                }
            }
        }
    }

    private static (byte R, byte G, byte B)[] RowColors(byte[] buf, int stride, int w, int h)
    {
        var res = new (byte, byte, byte)[h];
        int step = Math.Max(1, w / 120);
        var rs = new List<byte>(w / step + 2);
        var gs = new List<byte>(w / step + 2);
        var bs = new List<byte>(w / step + 2);
        for (int y = 0; y < h; y++)
        {
            rs.Clear(); gs.Clear(); bs.Clear();
            for (int x = 0; x < w; x += step)
            {
                int o = y * stride + x * 4;
                bs.Add(buf[o]); gs.Add(buf[o + 1]); rs.Add(buf[o + 2]);
            }
            res[y] = (Median(rs), Median(gs), Median(bs));
        }
        return res;
    }

    private static (byte R, byte G, byte B)[] ColColors(byte[] buf, int stride, int w, int h)
    {
        var res = new (byte, byte, byte)[w];
        int step = Math.Max(1, h / 120);
        var rs = new List<byte>(h / step + 2);
        var gs = new List<byte>(h / step + 2);
        var bs = new List<byte>(h / step + 2);
        for (int x = 0; x < w; x++)
        {
            rs.Clear(); gs.Clear(); bs.Clear();
            for (int y = 0; y < h; y += step)
            {
                int o = y * stride + x * 4;
                bs.Add(buf[o]); gs.Add(buf[o + 1]); rs.Add(buf[o + 2]);
            }
            res[x] = (Median(rs), Median(gs), Median(bs));
        }
        return res;
    }

    private static byte Median(List<byte> v)
    {
        if (v.Count == 0) return 255;
        v.Sort();
        return v[v.Count / 2];
    }

    private static bool Near(byte r, byte g, byte b, byte r2, byte g2, byte b2, int tol) =>
        Math.Abs(r - r2) <= tol && Math.Abs(g - g2) <= tol && Math.Abs(b - b2) <= tol;
}
