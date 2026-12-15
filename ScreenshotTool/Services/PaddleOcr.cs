using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ScreenshotTool.Services;

/// <summary>
/// PP-OCRv4（ONNX）识别：det（DBNet）找文本框 → 按行裁切 → rec（CTC）解码。
/// 这是主识别引擎；对代码、中英混排、带斜杠的 0 等都比 Tesseract 稳。
/// 模型与字典打进程序集，首次使用释放到 %LOCALAPPDATA%\ScreenshotTool\ppocr。
/// </summary>
internal static class PaddleOcr
{
    private static readonly object Gate = new();
    private static InferenceSession? _det;
    private static InferenceSession? _rec;
    private static string[]? _keys;
    private static bool _failed;

    public static bool IsAvailable
    {
        get
        {
            try { return EnsureLoaded() && _det is not null && _rec is not null && _keys is not null; }
            catch { return false; }
        }
    }

    private static bool EnsureLoaded()
    {
        lock (Gate)
        {
            if (_det is not null && _rec is not null && _keys is not null) return true;
            if (_failed) return false;

            try
            {
                string dir = ExtractModels();
                var opt = new SessionOptions();
                opt.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                _det = new InferenceSession(Path.Combine(dir, "ppocr_det.onnx"), opt);
                _rec = new InferenceSession(Path.Combine(dir, "ppocr_rec.onnx"), opt);
                _keys = File.ReadAllLines(Path.Combine(dir, "ppocr_keys.txt"));
                Log("ppocr 就绪 det=" + string.Join(",", _det.InputMetadata.Keys)
                    + " rec=" + string.Join(",", _rec.InputMetadata.Keys));
                return true;
            }
            catch (Exception ex)
            {
                _failed = true;
                Log("ppocr 初始化失败：" + ex.GetType().Name + " " + ex.Message
                    + (ex.InnerException is null ? "" : " / " + ex.InnerException.Message));
                return false;
            }
        }
    }

    private static string ExtractModels()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ScreenshotTool", "ppocr");
        Directory.CreateDirectory(dir);

        var asm = Assembly.GetExecutingAssembly();
        Extract(asm, "ScreenshotTool.Assets.ppocr_det.onnx", Path.Combine(dir, "ppocr_det.onnx"));
        Extract(asm, "ScreenshotTool.Assets.ppocr_rec.onnx", Path.Combine(dir, "ppocr_rec.onnx"));
        Extract(asm, "ScreenshotTool.Assets.ppocr_keys.txt", Path.Combine(dir, "ppocr_keys.txt"));
        return dir;
    }

    private static void Extract(Assembly asm, string resName, string file)
    {
        using var res = asm.GetManifestResourceStream(resName)
            ?? throw new FileNotFoundException("缺少内置资源 " + resName);
        long len = res.Length;
        if (File.Exists(file) && new FileInfo(file).Length == len) return;

        string tmp = file + ".tmp";
        using (var fs = File.Create(tmp)) res.CopyTo(fs);
        File.Move(tmp, file, true);
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenshotTool");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "ocr.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
        }
        catch { }
    }

    // ================= 对外入口 =================

    /// <summary>识别整张图，返回按视觉行排好的文本。</summary>
    public static string Recognize(Bitmap src)
    {
        if (!EnsureLoaded()) throw new InvalidOperationException("PP-OCR 引擎不可用");

        // 小字图先整体放大 2 倍：字高不到 40px 时 det 的框会贴着笔画，逗号、下划线被切掉
        var items = Detect(src);
        if (items.Count > 0)
        {
            double avgH = items.Average(b => b.H);
            if (avgH < 40 && src.Width * 2 <= 4000 && src.Height * 2 <= 4000)
            {
                using var big = new Bitmap(src.Width * 2, src.Height * 2, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(big))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, 0, 0, big.Width, big.Height);
                }
                return Recognize(big);
            }
        }
        if (Environment.GetEnvironmentVariable("OCR_DEBUG") == "1")
        {
            var dbg = new StringBuilder();
            foreach (var b in items) dbg.AppendLine($"box {b.X},{b.Y} {b.W}x{b.H} s={b.Score:F2}");
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ppocr_dbg.txt"), dbg.ToString());
        }
        var lines = MergeRow(items);
        lines = ExtendRows(src, lines);
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            string text = FixCode(RecognizeLine(src, line));
            if (text.Length > 0) sb.AppendLine(text);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 识别模型分不清带斜杠的 0 和 O：`0xaf` 常读成 `Oxaf`。
    /// 代码里十六进制的 `0x` 是固定写法，`Ox`/`ox`/`0×` 开头的串一律按 0x 修正。
    /// 代码行里的全角逗号 `，` 也还原成半角 `,`，方便直接复制进编译器。
    /// </summary>
    private static string FixCode(string s)
    {
        // 先修正 0x：`Oxaf，` 这类行在修正前没有 `0x` 特征，要先修正再判断是不是代码行
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c == 'O' || c == 'o' || c == '0') && i + 1 < s.Length)
            {
                char n = s[i + 1];
                bool hexTail = i + 2 < s.Length && Uri.IsHexDigit(s[i + 2]);
                if ((n == 'x' || n == 'X' || n == '×') && hexTail)
                {
                    sb.Append("0x");
                    i += 1;
                    continue;
                }
            }
            sb.Append(c);
        }
        s = sb.ToString();

        bool codeLine = s.Contains("0x") || s.Contains("0X") || s.Contains("//") || s.Contains("/*")
            || s.Contains("=") || s.Contains("{") || s.Contains("}") || s.Contains(";");
        if (codeLine) s = s.Replace('，', ',').Replace('；', ';').Replace('：', ':');
        if (codeLine) s = s.Replace("／／", "//").Replace('／', '/');
        return s;
    }

    // ================= det：DBNet =================

    private sealed class TextBox
    {
        public int X, Y, W, H;
        public float Score;
        /// <summary>合并成这一行的原始子框，用来判断词与词之间要不要补空格。</summary>
        public List<TextBox>? Parts;
    }

    private static List<TextBox> Detect(Bitmap src)
    {
        // 放大到长边 ~1600：真机截图字高只有 30px 左右，太小会漏笔画
        const int targetSide = 1600;
        double scale = (double)targetSide / Math.Max(src.Width, src.Height);
        int w = (int)Math.Round(src.Width * scale / 32) * 32;
        int h = (int)Math.Round(src.Height * scale / 32) * 32;

        using var resized = new Bitmap(w, h);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(src, new Rectangle(0, 0, w, h));
        }

        var input = ToTensor(resized, w, h, 0.5f, 0.5f);
        DenseTensor<float> map;
        lock (Gate)
        {
            using var outputs = _det!.Run(new[] { NamedOnnxValue.CreateFromTensor("x", input) });
            map = (DenseTensor<float>)outputs.First().AsTensor<float>().Clone();
        }

        int mh = map.Dimensions[2], mw = map.Dimensions[3];
        var prob = new float[mh * mw];
        for (int i = 0; i < prob.Length; i++) prob[i] = map[0, 0, i / mw, i % mw];

        // 二值化 → 连通域 → 外接矩形（简化版 DBNet 后处理，代码/终端截图够用）
        const float thr = 0.3f;
        var mask = new bool[mh * mw];
        for (int i = 0; i < prob.Length; i++) mask[i] = prob[i] > thr;

        var boxes = new List<TextBox>();
        var visited = new bool[mh * mw];
        int[] dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        int[] dy = { 0, 0, 1, -1, 1, -1, 1, -1 };
        for (int y = 0; y < mh; y++)
            for (int x = 0; x < mw; x++)
            {
                int idx = y * mw + x;
                if (!mask[idx] || visited[idx]) continue;

                int minX = x, maxX = x, minY = y, maxY = y, cnt = 0;
                float sum = 0;
                var stack = new Stack<int>();
                stack.Push(idx);
                visited[idx] = true;
                while (stack.Count > 0)
                {
                    int p = stack.Pop(); cnt++;
                    int px = p % mw, py = p / mw;
                    sum += prob[p];
                    if (px < minX) minX = px; if (px > maxX) maxX = px;
                    if (py < minY) minY = py; if (py > maxY) maxY = py;
                    for (int d = 0; d < 8; d++)
                    {
                        int nx = px + dx[d], ny = py + dy[d];
                        if (nx < 0 || ny < 0 || nx >= mw || ny >= mh) continue;
                        int np = ny * mw + nx;
                        if (mask[np] && !visited[np]) { visited[np] = true; stack.Push(np); }
                    }
                }
                if (cnt < 20) continue;

                var box = new TextBox
                {
                    X = (int)(minX / scale), Y = (int)(minY / scale),
                    W = (int)((maxX - minX) / scale), H = (int)((maxY - minY) / scale),
                    Score = sum / cnt
                };
                if (box.W < 4 || box.H < 4) continue;
                boxes.Add(box);
            }

        return boxes;
    }

    /// <summary>
    /// 每行的裁切范围向右延伸到"同一纵向带里下一个框的左边界"，这样 det 漏掉的
    /// 行尾逗号、分号、右括号也能进到 rec 的视野。没有更靠右的框就到图片右边缘。
    /// </summary>
    private static List<TextBox> ExtendRows(Bitmap src, List<TextBox> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var a = lines[i];
            int right = src.Width;
            foreach (var b in lines)
            {
                if (ReferenceEquals(a, b)) continue;
                // b 与 a 在同一纵向带（纵向重叠 ≥ 50%）
                int y1 = Math.Max(a.Y, b.Y), y2 = Math.Min(a.Y + a.H, b.Y + b.H);
                if (Math.Max(0, y2 - y1) < Math.Min(a.H, b.H) * 0.5) continue;
                if (b.X >= a.X + a.W && b.X < right) right = b.X;
            }
            a.W = Math.Max(a.W, Math.Min(right - a.X, a.W * 2));
        }
        return lines;
    }

    // ================= rec：CTC =================

    private static string RecognizeLine(Bitmap src, TextBox box)
    {
        // 一行由多个子框合并、且子框间隙很大（如 `uint8_t` 和 `commands` 之间）时，
        // 整行送 rec 会把空格吃掉；拆成几段分别识别，再用空格拼回去
        var parts = box.Parts;
        if (parts is { Count: > 1 })
        {
            var sorted = parts.OrderBy(p => p.X).ToList();
            var segments = new List<(int X, int W)> { (sorted[0].X, sorted[0].W) };
            for (int i = 1; i < sorted.Count; i++)
            {
                var prev = segments[^1];
                int gap = sorted[i].X - (prev.X + prev.W);
                if (gap > Math.Max(sorted[i].H, sorted[i - 1].H) * 1.5)
                    segments.Add((sorted[i].X, sorted[i].W));
                else
                    segments[^1] = (prev.X, sorted[i].X + sorted[i].W - prev.X);
            }

            if (segments.Count > 1)
            {
                var pieces = new List<string>();
                for (int i = 0; i < segments.Count; i++)
                {
                    // 每段向右延伸到下一段起点前半个字宽处，让行尾逗号进入裁切范围，又不切到下一个字
                    int sw = i + 1 < segments.Count
                        ? segments[i + 1].X - segments[i].X - box.H / 2
                        : box.X + box.W - segments[i].X;   // 最后一段用到行尾扩展后的右边界
                    sw = Math.Max(sw, segments[i].W);
                    string piece = RecognizeSegment(src, segments[i].X, sw, box.Y, box.H);
                    if (piece.Length > 0) pieces.Add(piece);
                }
                return string.Join(" ", pieces);
            }
        }

        return RecognizeSegment(src, box.X, box.W, box.Y, box.H);
    }

    private static string RecognizeSegment(Bitmap src, int x, int w, int y, int h)
    {
        // det 的框偏紧：逗号、下划线在框外；视频字体的 f、括号顶部会超出框顶。
        // 左右扩 1/4 高度、上下扩 1/2 高度，让整字进入裁切范围
        int px = Math.Max(2, h / 4), py = Math.Max(4, h / 2);
        var rect = Rectangle.FromLTRB(
            Math.Max(0, x - px), Math.Max(0, y - py),
            Math.Min(src.Width, x + w + px), Math.Min(src.Height, y + h + py));
        if (rect.Width < 8 || rect.Height < 8) return "";

        using var crop = src.Clone(rect, src.PixelFormat);
        return RecognizeCrop(crop);
    }

    /// <summary>
    /// 同一视觉行的所有框合成一个裁切范围：`0x8d,` 和 `0x14,` 中间隔着两个空格，
    /// det 会切成两块；`=` 和 `{` 也是。按行合并后一起送 rec 才能读出逗号和空格。
    /// </summary>
    private static List<TextBox> MergeRow(List<TextBox> boxes)
    {
        var sorted = boxes.OrderBy(b => b.Y).ToList();
        var rows = new List<TextBox>();
        foreach (var b in sorted)
        {
            // 找纵向重叠最大的那一行；没有就新开一行
            TextBox? best = null;
            int bestOverlap = 0;
            foreach (var row in rows)
            {
                int y1 = Math.Max(row.Y, b.Y), y2 = Math.Min(row.Y + row.H, b.Y + b.H);
                int overlap = Math.Max(0, y2 - y1);
                if (overlap > bestOverlap && overlap >= Math.Min(row.H, b.H) * 0.5)
                { bestOverlap = overlap; best = row; }
            }

            if (best is null)
            {
                rows.Add(new TextBox { X = b.X, Y = b.Y, W = b.W, H = b.H, Score = b.Score, Parts = [b] });
            }
            else
            {
                int x1 = Math.Min(best.X, b.X), y1 = Math.Min(best.Y, b.Y);
                int x2 = Math.Max(best.X + best.W, b.X + b.W), y2 = Math.Max(best.Y + best.H, b.Y + b.H);
                best.X = x1; best.Y = y1; best.W = x2 - x1; best.H = y2 - y1;
                best.Score = Math.Max(best.Score, b.Score);
                best.Parts!.Add(b);
            }
        }
        return rows;
    }

    private static unsafe string RecognizeCrop(Bitmap crop)
    {
        const int H = 48;
        double ratio = (double)crop.Height / H;
        int targetW = (int)Math.Round(crop.Width / ratio);
        if (targetW < 16) targetW = 16;
        int W = Math.Max(32, (int)Math.Round(targetW / 32.0) * 32);

        using var resized = new Bitmap(W, H, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.Clear(Color.White);
            g.DrawImage(crop, new Rectangle(0, 0, Math.Min(W, targetW), H));
        }

        var input = ToTensor(resized, W, H, 0.5f, 0.5f);
        DenseTensor<float> logits;
        lock (Gate)
        {
            using var outputs = _rec!.Run(new[] { NamedOnnxValue.CreateFromTensor("x", input) });
            logits = (DenseTensor<float>)outputs.First().AsTensor<float>().Clone();
        }

        int T = logits.Dimensions[1], C = logits.Dimensions[2];
        var keys = _keys!;
        var sb = new StringBuilder();
        int last = -1;
        for (int t = 0; t < T; t++)
        {
            int best = 0; float bv = float.MinValue;
            for (int c = 0; c < C; c++)
            {
                float v = logits[0, t, c];
                if (v > bv) { bv = v; best = c; }
            }
            if (best == last) continue;
            last = best;
            if (best == 0 || best > keys.Length) continue;   // 0 = blank
            sb.Append(keys[best - 1]);
        }
        return sb.ToString();
    }

    // ================= 共用 =================

    private static DenseTensor<float> ToTensor(Bitmap bmp, int w, int h, float mean, float std)
    {
        var input = new DenseTensor<float>(new[] { 1, 3, h, w });
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        int stride = data.Stride;
        var buf = new byte[stride * h];
        Marshal.Copy(data.Scan0, buf, 0, buf.Length);
        bmp.UnlockBits(data);

        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = y * stride + x * 3;
                input[0, 0, y, x] = (buf[o + 2] / 255f - mean) / std;
                input[0, 1, y, x] = (buf[o + 1] / 255f - mean) / std;
                input[0, 2, y, x] = (buf[o] / 255f - mean) / std;
            }
        return input;
    }
}
