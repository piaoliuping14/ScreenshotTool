using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Text;
using Tesseract;
using DImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ScreenshotTool.Services;

/// <summary>
/// 英文（拉丁字母）识别。Windows.Media.Ocr 在本机只有中文模型，
/// 纯英文会把 l 认成 I、把 Tool 认成 T00，所以拉丁文本改走 Tesseract eng。
/// 模型打进程序集，首次使用时释放到 %LOCALAPPDATA%\ScreenshotTool\tessdata。
/// </summary>
internal static class TesseractOcr
{
    private static readonly object Gate = new();
    private static TesseractEngine? _engine;
    private static bool _failed;

    public static bool IsAvailable
    {
        get
        {
            try { return GetEngine() is not null; }
            catch { return false; }
        }
    }

    private static TesseractEngine? GetEngine()
    {
        if (_engine is not null) return _engine;
        if (_failed) return null;

        lock (Gate)
        {
            if (_engine is not null) return _engine;
            if (_failed) return null;

            try
            {
                UseSelfExtractedNatives();
                string dir = ExtractTessData();
                var e = new TesseractEngine(dir, "eng", EngineMode.Default);
                e.SetVariable("preserve_interword_spaces", "1");
                e.DefaultPageSegMode = PageSegMode.Auto;
                _engine = e;
                Log("eng 引擎就绪 " + e.Version);
            }
            catch (Exception ex)
            {
                _failed = true;
                Log("eng 引擎初始化失败：" + ex.GetType().Name + " " + ex.Message
                    + (ex.InnerException is null ? "" : " / " + ex.InnerException.Message));
            }
            return _engine;
        }
    }

    /// <summary>
    /// 单文件发布时原生库被解包到 %TEMP%\.net\…，而 InteropDotNet 只按程序集目录找，
    /// 拿不到路径就抛 ArgumentNullException(path1)，英文引擎会静默失效。
    /// 这里把真正的解包目录告诉它，代码逻辑不用改。
    /// </summary>
    private static void UseSelfExtractedNatives()
    {
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is not string dirs || dirs.Length == 0) return;

        foreach (var d in dirs.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            bool hit = File.Exists(Path.Combine(d, "x64", "tesseract50.dll"))
                    || File.Exists(Path.Combine(d, "tesseract50.dll"));
            if (!hit) continue;
            InteropDotNet.LibraryLoader.Instance.CustomSearchPath = d;
            return;
        }
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenshotTool");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "ocr.log");
            var info = new FileInfo(file);
            if (info.Exists && info.Length > 256 * 1024) File.WriteAllText(file, "");
            File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
        }
        catch
        {
            // 日志失败不影响识别
        }
    }

    private static string ExtractTessData()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ScreenshotTool", "tessdata");
        string file = Path.Combine(dir, "eng.traineddata");

        var asm = Assembly.GetExecutingAssembly();
        using var res = asm.GetManifestResourceStream("ScreenshotTool.Assets.eng.traineddata")
                        ?? throw new FileNotFoundException("缺少内置的 eng.traineddata");

        long srcLen = res.Length;
        if (File.Exists(file) && new FileInfo(file).Length == srcLen) return dir;

        Directory.CreateDirectory(dir);
        string tmp = file + ".tmp";
        using (var fs = File.Create(tmp)) res.CopyTo(fs);
        File.Move(tmp, file, true);
        return dir;
    }

    public static string Recognize(Bitmap source)
    {
        var engine = GetEngine() ?? throw new InvalidOperationException("英文识别引擎不可用");

        using var prepared = Prepare(source);
        using var ms = new MemoryStream();
        prepared.Save(ms, DImageFormat.Png);

        lock (Gate)
        {
            using var pix = Pix.LoadFromMemory(ms.ToArray());
            using var page = engine.Process(pix, PageSegMode.Auto);
            return Compose(page);
        }
    }

    /// <summary>
    /// 只认一行（代码行复核用）：按单行模式跑，放大后小字命中率明显更高。
    /// </summary>
    public static string RecognizeLine(Bitmap source)
    {
        var engine = GetEngine() ?? throw new InvalidOperationException("英文识别引擎不可用");

        using var prepared = Prepare(source);
        using var ms = new MemoryStream();
        prepared.Save(ms, DImageFormat.Png);

        lock (Gate)
        {
            using var pix = Pix.LoadFromMemory(ms.ToArray());
            using var page = engine.Process(pix, PageSegMode.SingleLine);
            return (page.GetText() ?? "").Replace("\r", "").Replace("\n", " ").Trim();
        }
    }

    /// <summary>
    /// 整张图跑一遍，返回每个词的文字和它在原图上的坐标。
    /// 中英混排时用它给系统中文模型漏认/错认的英文词做校正：按位置把两边对上，
    /// 中文模型负责中文，英文模型负责拉丁词，避免各裁一小块导致误判。
    /// </summary>
    public static List<(string Text, Rectangle Rect)> RecognizeWords(Bitmap source)
    {
        var words = new List<(string Text, Rectangle Rect)>();
        var engine = GetEngine();
        if (engine is null) return words;

        double scale = ComputeScale(source);
        using var prepared = Prepare(source, scale);

        using var ms = new MemoryStream();
        prepared.Save(ms, DImageFormat.Png);
        lock (Gate)
        {
            using var pix = Pix.LoadFromMemory(ms.ToArray());
            using var page = engine.Process(pix, PageSegMode.Auto);
            using var iter = page.GetIterator();
            iter.Begin();
            do
            {
                string t = (iter.GetText(PageIteratorLevel.Word) ?? "").Trim();
                if (t.Length == 0) continue;
                if (!iter.TryGetBoundingBox(PageIteratorLevel.Word, out var b)) continue;
                int x = (int)Math.Round(b.X1 / scale);
                int y = (int)Math.Round(b.Y1 / scale);
                int w = Math.Max(1, (int)Math.Round((b.X2 - b.X1) / scale));
                int h = Math.Max(1, (int)Math.Round((b.Y2 - b.Y1) / scale));
                words.Add((t, new Rectangle(x, y, w, h)));
            } while (iter.Next(PageIteratorLevel.Word));
        }
        return words;
    }

    /// <summary>深色截图先反色，保证"白底黑字"；过小的图放大到长边 1600 左右。</summary>
    private static double ComputeScale(Bitmap src)
    {
        int longSide = Math.Max(src.Width, src.Height);
        return longSide < 900 ? Math.Min(3, 1600.0 / Math.Max(1, longSide)) : 1;
    }

    private static Bitmap Prepare(Bitmap src) => Prepare(src, ComputeScale(src));

    private static Bitmap Prepare(Bitmap src, double scale)
    {
        double lum = AverageLuminance(src);
        bool invert = lum < 120;

        if (!invert && Math.Abs(scale - 1) < 0.01) return new Bitmap(src);

        var dst = new Bitmap(
            Math.Max(1, (int)Math.Round(src.Width * scale)),
            Math.Max(1, (int)Math.Round(src.Height * scale)));
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.Clear(Color.White);

        if (invert)
        {
            using var attrs = new ImageAttributes();
            attrs.SetColorMatrix(new ColorMatrix(new[]
            {
                new float[] { -1, 0, 0, 0, 0 },
                new float[] { 0, -1, 0, 0, 0 },
                new float[] { 0, 0, -1, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },
                new float[] { 1, 1, 1, 0, 1 }
            }));
            g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height),
                0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        }
        else
        {
            g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height),
                0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        }
        return dst;
    }

    private static double AverageLuminance(Bitmap bmp)
    {
        double sum = 0;
        int n = 0;
        int stepX = Math.Max(1, bmp.Width / 120);
        int stepY = Math.Max(1, bmp.Height / 120);
        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                n++;
            }
        }
        return n == 0 ? 255 : sum / n;
    }

    // ================= 取出带坐标的词，交给共用重组逻辑 =================

    private static string Compose(Page page)
    {
        var words = new List<OcrTextWord>();
        using var iter = page.GetIterator();
        iter.Begin();

        do
        {
            string t = (iter.GetText(PageIteratorLevel.Word) ?? "").Trim();
            if (t.Length == 0) continue;
            if (!iter.TryGetBoundingBox(PageIteratorLevel.Word, out var r)) continue;
            words.Add(new OcrTextWord(t, r.X1, r.Y1, r.X2 - r.X1, r.Y2 - r.Y1));
        } while (iter.Next(PageIteratorLevel.Word));

        return OcrComposer.Compose(words);
    }

    /// <summary>进程退出前释放引擎，避免 Tesseract 的 ObjectCache 在退出时打 LEAK 警告。</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }
}
