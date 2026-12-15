using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace ScreenshotTool.Services;

/// <summary>
/// Windows 自带 OCR（Windows.Media.Ocr）。
/// 输出按"视觉行"重组：先按纵向中心把碎片聚成一行，再按横向间隙决定要不要补空格，
/// 避免中文一句话被引擎切成好几行，同时保留缩进和列对齐。
/// </summary>
internal static class OcrService
{
    private static OcrEngine? _engine;

    public static bool IsAvailable => PaddleOcr.IsAvailable || GetEngine() is not null || TesseractOcr.IsAvailable;

    private static OcrEngine? GetEngine()
    {
        if (_engine is not null) return _engine;
        try { _engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN")); } catch { }
        if (_engine is null)
        {
            try { _engine = OcrEngine.TryCreateFromUserProfileLanguages(); } catch { }
        }
        return _engine;
    }

    /// <summary>
    /// 主引擎 PP-OCRv4；不可用时退回 Tesseract / 系统 OCR。
    /// </summary>
    public static async Task<string> RecognizeAsync(Bitmap bitmap)
    {
        if (PaddleOcr.IsAvailable)
        {
            try
            {
                string? text = await Task.Run(() => PaddleOcr.Recognize(bitmap));
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch
            {
                // PP-OCR 失败就退回兜底引擎
            }
        }

        // 视频里的高亮框/表格线会被当成笔画吃掉整行字，识别前先抹掉
        using var clean = ImageCleanup.RemoveFrames(bitmap);
        var src = clean;

        string zhText = "";
        try
        {
            zhText = await RecognizeChineseAsync(src);
        }
        catch
        {
            // 没有中文语言包时直接走英文引擎
        }

        if (TesseractOcr.IsAvailable && ShouldUseEnglish(zhText))
        {
            try
            {
                string en = TesseractOcr.Recognize(src);
                if (en.Trim().Length > 0) return BalanceBraces(en);
            }
            catch
            {
                // 英文引擎失败就退回中文模型的结果
            }
        }

        if (zhText.Trim().Length == 0 && !TesseractOcr.IsAvailable)
            throw new InvalidOperationException("系统没有可用的 OCR 引擎");

        return zhText;
    }

    private static async Task<string> RecognizeChineseAsync(Bitmap bitmap)
    {
        var engine = GetEngine() ?? throw new InvalidOperationException("系统没有可用的 OCR 语言包");

        // 小图放大能救小字（和原来一样放 2 倍）；但高 DPI 截屏本身已经很大，再翻倍会让
        // 系统模型把 0 认成 @、逗号认成别的，整行崩掉，所以大图按级退回 1.5 / 1 倍
        int longSide = Math.Max(bitmap.Width, bitmap.Height);
        double factor = longSide <= 1200 ? 2 : longSide <= 2400 ? 1.5 : 1;
        using var scaled = factor > 1.01 ? ScaleUp(bitmap, factor) : null;
        var src = scaled ?? bitmap;

        using var ms = new MemoryStream();
        src.Save(ms, ImageFormat.Png);
        var bytes = ms.ToArray();

        var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        ras.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(ras);
        using var sb = await decoder.GetSoftwareBitmapAsync();
        var result = await engine.RecognizeAsync(sb);

        var lines = CollectWords(result);
        // 中文模型对纯 ASCII 的行（代码、路径、数字）容易漏行、把字母拆开：
        // 先用英文模型的行把它换掉/补齐，再逐词修正夹在中文句子里的英文词
        List<(string Text, Rectangle Rect)> en = new();
        if (TesseractOcr.IsAvailable)
        {
            try { en = TesseractOcr.RecognizeWords(src); } catch { }
            if (en.Count > 0)
            {
                var replaced = MergeEnglishLines(lines, en);
                // 已经被英文整行替换过的行不再逐词修，否则英文词会被自己再盖一次（uint8tt）
                FixLatinWords(lines.Where(l => !replaced.Contains(l)).ToList(), en);
            }
        }

        if (Environment.GetEnvironmentVariable("OCR_DEBUG") == "1")
        {
            var dbg = new StringBuilder();
            dbg.AppendLine("== CN lines ==");
            foreach (var l in lines)
                dbg.AppendLine("[" + string.Join(" | ", l.Select(w => $"{w.Text}@{w.X:F0},{w.Y:F0}")) + "]");
            dbg.AppendLine("== EN words ==");
            foreach (var w in en) dbg.AppendLine($"{w.Text} @{w.Rect.X},{w.Rect.Y} {w.Rect.Width}x{w.Rect.Height}");
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ocr_debug.txt"), dbg.ToString());
        }

        var final = BalanceBraces(FixCode(FixHex(OcrComposer.Compose(Flatten(lines)))));
        DumpIfEnabled(src, lines, en, final);
        return final;
    }

    /// <summary>
    /// 真机取证：程序目录放一个 ocr_dump.on 文件，就会把每次识别的输入图、
    /// 中文模型原始行、英文模型词框和最终文本存到 %LOCALAPPDATA%\ScreenshotTool\dump 下。
    /// 只在排查时用，平时没有这个文件就什么都不做。
    /// </summary>
    private static void DumpIfEnabled(Bitmap img, List<List<OcrTextWord>> lines,
        List<(string Text, Rectangle Rect)> en, string final)
    {
        try
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenshotTool");
            if (!File.Exists(Path.Combine(root, "ocr_dump.on"))) return;

            string dir = Path.Combine(root, "dump", DateTime.Now.ToString("HHmmss_fff"));
            Directory.CreateDirectory(dir);
            img.Save(Path.Combine(dir, "input.png"), ImageFormat.Png);

            var sb = new StringBuilder();
            sb.AppendLine($"size={img.Width}x{img.Height}  eng={TesseractOcr.IsAvailable}");
            sb.AppendLine("== CN lines ==");
            foreach (var l in lines)
                sb.AppendLine("[" + string.Join(" | ", l.Select(w => $"{w.Text}@{w.X:F0},{w.Y:F0},{w.W:F0}x{w.H:F0}")) + "]");
            sb.AppendLine("== EN words ==");
            foreach (var w in en) sb.AppendLine($"{w.Text} @{w.Rect.X},{w.Rect.Y} {w.Rect.Width}x{w.Rect.Height}");
            sb.AppendLine("== FINAL ==");
            sb.AppendLine(final);
            File.WriteAllText(Path.Combine(dir, "result.txt"), sb.ToString());
        }
        catch
        {
            // 取证失败不影响识别
        }
    }

    /// <summary>
    /// 代码里的固定写法：下划线常被引擎吞掉（uint8_t → uint8t）、注释前的空格也会丢，这里补回。
    /// 只认标准整型名，不改其它词，避免把普通单词拆出下划线。
    /// </summary>
    private static string FixCode(string text)
    {
        text = Regex.Replace(text, @"\b(u?int(?:8|16|32|64)?)t\b", "$1_t");
        text = Regex.Replace(text, @"\bsize\s*t\b", "size_t");
        text = Regex.Replace(text, @"\bssize\s*t\b", "ssize_t");
        text = text.Replace(",//", ", //");
        return text;
    }

    /// <summary>代码块被截掉末尾的 } 时（引擎常把单独的 } 当噪声丢掉）补回，避免左右括号数量对不上。</summary>
    private static string BalanceBraces(string text)
    {
        int open = 0, close = 0;
        foreach (char c in text)
        {
            if (c == '{') open++;
            else if (c == '}') close++;
        }
        if (open <= close) return text;
        return text.TrimEnd() + "\n" + new string('}', open - close);
    }

    private static bool HasHan(List<List<OcrTextWord>> lines)
    {
        foreach (var line in lines)
            foreach (var w in line)
                foreach (char c in w.Text)
                    if (c >= '\u4E00' && c <= '\u9FFF') return true;
        return false;
    }

    private static List<List<OcrTextWord>> CollectWords(OcrResult result)
    {
        var lines = new List<List<OcrTextWord>>();
        foreach (var line in result.Lines)
        {
            var words = new List<OcrTextWord>();
            foreach (var w in line.Words)
            {
                string t = (w.Text ?? "").Trim();
                if (t.Length == 0) continue;
                var r = w.BoundingRect;
                words.Add(new OcrTextWord(t, r.X, r.Y, r.Width, r.Height));
            }
            if (words.Count > 0) lines.Add(words);
        }
        return lines;
    }

    private static List<OcrTextWord> Flatten(List<List<OcrTextWord>> lines)
    {
        var all = new List<OcrTextWord>();
        foreach (var l in lines) all.AddRange(l);
        return all;
    }

    // ============ 中文模型认不准拉丁字母：把英文词单独交给英文模型重认 ============

    private const int MaxLatinFix = 160;

    private static void FixLatinWords(List<List<OcrTextWord>> lines, List<(string Text, Rectangle Rect)> en)
    {
        var targets = new List<(List<OcrTextWord> Line, int Start, int End, string Orig, OcrTextWord Union, Rectangle Rect)>();

        foreach (var line in lines)
        {
            int i = 0;
            while (i < line.Count && targets.Count < MaxLatinFix)
            {
                if (!IsLatinToken(line[i].Text)) { i++; continue; }

                int start = i;
                double x1 = line[i].X, y1 = line[i].Y, x2 = line[i].X + line[i].W, y2 = line[i].Y + line[i].H;
                var joined = new StringBuilder(line[i].Text);
                int j = i + 1;
                while (j < line.Count && IsLatinToken(line[j].Text))
                {
                    double gap = line[j].X - x2;
                    // 只拼接"被中文模型从中间切开"的同一个词（字距几乎为 0）；有正常空格的是两个词，不能并
                    if (gap > 0.06 * line[j].H) break;
                    x1 = Math.Min(x1, line[j].X);
                    y1 = Math.Min(y1, line[j].Y);
                    x2 = Math.Max(x2, line[j].X + line[j].W);
                    y2 = Math.Max(y2, line[j].Y + line[j].H);
                    joined.Append(line[j].Text);
                    j++;
                }

                var rect = new Rectangle(
                    (int)Math.Floor(x1),
                    (int)Math.Floor(y1),
                    Math.Max(1, (int)Math.Ceiling(x2 - x1)),
                    Math.Max(1, (int)Math.Ceiling(y2 - y1)));
                var union = new OcrTextWord(joined.ToString(), x1, y1, x2 - x1, y2 - y1);
                targets.Add((line, start, j, NormalizeToken(joined.ToString()), union, rect));
                i = j;
            }
        }

        if (targets.Count == 0) return;

        if (en.Count == 0) return;

        // 先按位置分配英文模型的词，再倒序改（删除多余词时索引不会错位）
        var used = new bool[en.Count];
        var cands = new string[targets.Count];
        var candRight = new double[targets.Count];
        for (int k = 0; k < targets.Count; k++)
        {
            var hits = new List<(int Idx, string Text, Rectangle Rect)>();
            for (int i = 0; i < en.Count; i++)
            {
                if (used[i]) continue;
                if (!Matches(en[i].Rect, targets[k].Rect)) continue;
                used[i] = true;
                hits.Add((i, en[i].Text, en[i].Rect));
            }
            if (hits.Count == 0) continue;
            hits.Sort((a, b) => a.Rect.X.CompareTo(b.Rect.X));
            cands[k] = JoinPieces(hits);
            candRight[k] = hits.Max(h => h.Rect.Right);
        }

        for (int k = targets.Count - 1; k >= 0; k--)
        {
            var (line, start, end, orig, union, _) = targets[k];
            string cand = (cands[k] ?? "").Trim();
            if (!AcceptFix(orig, cand)) continue;

            line[start] = union with { Text = cand };
            // 中文模型把一个词拆成两段（uint8 / t）时，英文整词会盖住后面那段，
            // 只替换前半段会留下重复尾巴（uint8tt、0xaff），这里一并吃掉
            while (end < line.Count && line[end].X < candRight[k] && IsLatinToken(line[end].Text))
                end++;
            if (end - start > 1) line.RemoveRange(start + 1, end - start - 1);
        }
    }

    // ============ 纯 ASCII 的行：整行改用英文模型的切分 ============

    /// <summary>
    /// 中文模型遇到代码/路径/数字行会漏行（整行丢掉）或把字母拆成一个个"词"。
    /// 英文模型对这类行的切分更靠谱，所以按行对齐后整行替换；中文行保持不动。
    /// </summary>
    private static HashSet<List<OcrTextWord>> MergeEnglishLines(List<List<OcrTextWord>> lines, List<(string Text, Rectangle Rect)> en)
    {
        var replaced = new HashSet<List<OcrTextWord>>();
        var words = en
            .Where(e => !string.IsNullOrWhiteSpace(e.Text) && e.Rect.Width > 0 && e.Rect.Height > 0)
            .Select(e => new OcrTextWord(e.Text, e.Rect.X, e.Rect.Y, e.Rect.Width, e.Rect.Height))
            .ToList();
        if (words.Count == 0) return replaced;

        // 英文词按纵向中心聚成行
        var enLines = new List<List<OcrTextWord>>();
        foreach (var w in words.OrderBy(w => w.Cy))
        {
            var hit = enLines.FirstOrDefault(l =>
                Math.Abs(l.Average(x => x.Cy) - w.Cy) <= Math.Max(4, w.H * 0.55));
            if (hit is null) enLines.Add(new List<OcrTextWord> { w });
            else hit.Add(w);
        }

        foreach (var el in enLines)
        {
            double cy = el.Average(w => w.Cy);
            double hEn = Median(el.Select(w => w.H));

            int best = -1;
            double bestD = double.MaxValue;
            for (int i = 0; i < lines.Count; i++)
            {
                double d = Math.Abs(lines[i].Average(w => w.Cy) - cy);
                if (d < bestD) { bestD = d; best = i; }
            }

            double hCn = best >= 0 ? Median(lines[best].Select(w => w.H)) : 0;
            // 按"行中心 + 字高"对齐，不能拿整行高度比：含 { } 的行会被撑高一倍
            bool matched = best >= 0 && bestD <= Math.Max(4, Math.Min(hEn, hCn) * 0.6);

            if (matched)
            {
                // 中文行不动
                if (HasHanLine(lines[best])) continue;
                if (AlnumCount(el) < 1) continue;

                // 两边都读出来了就比一比：英文模型常把十六进制读成 QOx8d / 6xas5，
                // 中文模型又常丢尾字符，按可信度选，不是一味用英文
                string enText = string.Concat(el.Select(w => w.Text));
                string cnText = string.Concat(lines[best].Select(w => w.Text));
                if (LineScore(cnText) > LineScore(enText)) continue;

                // 同一视觉行里中文模型可能拆出好几个"行"，整行替换后要一起清掉，否则会重复
                var target = lines[best];
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(lines[i], target)) continue;
                    double hI = Median(lines[i].Select(w => w.H));
                    if (Math.Abs(lines[i].Average(w => w.Cy) - cy) <= Math.Min(hEn, hI) * 0.5
                        && !HasHanLine(lines[i]))
                        lines.RemoveAt(i);
                }
                target.Clear();
                target.AddRange(el);
                replaced.Add(target);
            }
            else if ((AlnumCount(el) >= 2 || IsBracketLine(el)) && !lines.Any(l => Math.Abs(l.Average(w => w.Cy) - cy) <= hEn * 0.8))
            {
                // 中文模型整行漏掉的（例如单独一行的 0xa5,），如果紧挨着一行文字就补回来
                bool near = lines.Any(l => Math.Abs(l.Average(w => w.Cy) - cy) <= hEn * 3.5);
                if (near) { lines.Add(el); replaced.Add(el); }
            }
        }

        return replaced;
    }

    /// <summary>
    /// 代码行复核：整页识别时 0x 字面量容易被整句上下文带偏（0xaf → 0xaff）。
    /// 只对"看起来写坏的十六进制"这一行单独裁出来、放大后按单行模式再认一次，比原来好才采用。
    /// </summary>
    private static void RecheckCodeLines(List<List<OcrTextWord>> lines, Bitmap src)
    {
        if (!TesseractOcr.IsAvailable) return;

        foreach (var line in lines)
        {
            if (line.Count == 0 || HasHanLine(line)) continue;

            string text = string.Concat(line.Select(w => w.Text));
            if (!HasBrokenHex(text)) continue;
            if (IsBracketLine(line)) continue;

            double x1 = line.Min(w => w.X), y1 = line.Min(w => w.Y);
            double x2 = line.Max(w => w.X + w.W), y2 = line.Max(w => w.Y + w.H);

            // 只取这一行本身，上下留一点点余量：留多了会把相邻行带进来，单行模式反而读串
            int pad = Math.Max(2, (int)((y2 - y1) * 0.12));
            var rect = Rectangle.FromLTRB(
                Math.Max(0, (int)x1 - pad),
                Math.Max(0, (int)y1 - pad),
                Math.Min(src.Width, (int)Math.Ceiling(x2) + pad),
                Math.Min(src.Height, (int)Math.Ceiling(y2) + pad));
            if (rect.Width < 8 || rect.Height < 8) continue;

            string cand;
            try
            {
                using var crop = src.Clone(rect, src.PixelFormat);
                // 单行复核靠放大取胜：长边补到 1200 左右（最多 3 倍），比整页那次的倍率更高
                int k = crop.Width > 0 ? Math.Clamp((int)Math.Round(1200.0 / crop.Width), 1, 3) : 1;
                using var big = k > 1 ? ScaleUp(crop, k) : null;
                cand = TesseractOcr.RecognizeLine(big ?? crop);
            }
            catch
            {
                continue;
            }

            cand = cand.Trim();
            // 只说"分数更高"不够：真机上单行模式会给出 ×、@、混杂汉字这种整行崩掉的结果，
            // 所以要求候选是纯 ASCII、每个 0x 字面量都写得对，并且分数领先 3 分以上才替换
            if (cand.Length == 0 || !AcceptFix(text, cand)) continue;
            if (!IsCleanAscii(cand) || HasBrokenHex(cand)) continue;
            if (LineScore(cand) < LineScore(text) + 3) continue;

            line.Clear();
            line.Add(new OcrTextWord(cand, x1, y1, x2 - x1, y2 - y1));
        }
    }

    /// <summary>候选行必须是纯 ASCII 的可打印代码字符，避免 ×、＠、混进汉字这类整行崩坏的结果。</summary>
    private static bool IsCleanAscii(string text)
    {
        foreach (char c in text)
            if (c < 0x20 || c > 0x7E) return false;
        return true;
    }

    /// <summary>行里有没有"写坏的十六进制"：QOx8d、6xas5、0xaff、0xas 这类。</summary>
    private static bool HasBrokenHex(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            if (!char.IsLetterOrDigit(text[i])) { i++; continue; }
            int j = i;
            while (j < text.Length && char.IsLetterOrDigit(text[j])) j++;
            string tok = text[i..j];
            i = j;

            int xi = tok.IndexOfAny(new[] { 'x', 'X' });
            if (xi <= 0 || xi >= tok.Length - 1) continue;

            string prefix = tok[..xi];
            string hex = tok[(xi + 1)..];
            bool badPrefix = !prefix.All(c => c == '0');
            bool badHex = hex.Length is not (2 or 4) || !hex.All(Uri.IsHexDigit);
            if (badPrefix || badHex) return true;
        }
        return false;
    }

    private static double Median(IEnumerable<double> values)
    {
        var a = values.Where(v => v > 0).OrderBy(v => v).ToArray();
        if (a.Length == 0) return 0;
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    /// <summary>只要行里有汉字，就用中文模型的结果（英文模型认不出汉字）。</summary>
    private static bool HasHanLine(List<OcrTextWord> line)
    {
        foreach (var w in line)
            foreach (char c in w.Text)
                if (c >= '\u4E00' && c <= '\u9FFF') return true;
        return false;
    }

    /// <summary>单独一行的括号/分号（代码里的 } 常被整行漏掉）。</summary>
    private static bool IsBracketLine(List<OcrTextWord> line)
    {
        if (line.Count == 0) return false;
        foreach (var w in line)
            foreach (char c in w.Text)
                if (c is not ('{' or '}' or '(' or ')' or '[' or ']' or ';' or ',')) return false;
        return true;
    }

    /// <summary>
    /// 一行文本的可信度：字符越全越好；十六进制字面量写坏、字母被拆成碎片都要扣分。
    /// 两边结果先过一遍 0x 修正再比，避免"可修的错"被判成差。
    /// </summary>
    private static int LineScore(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return -999;

        text = FixHex(text);
        int score = 0, i = 0;
        while (i < text.Length)
        {
            if (!char.IsLetterOrDigit(text[i])) { i++; continue; }
            int j = i;
            while (j < text.Length && char.IsLetterOrDigit(text[j])) j++;
            string tok = text[i..j];
            i = j;

            score += tok.Length;
            if (tok.Length == 1) score -= 2;            // u 1 n t 0 这种被拆开的字母

            int xi = tok.IndexOfAny(new[] { 'x', 'X' });
            if (xi <= 0) continue;
            string prefix = tok[..xi];
            string hex = tok[(xi + 1)..];
            if (!prefix.All(ch => ch == '0')) score -= 4;                       // Qx00、6xas5
            if (hex.Length is 0 or > 4 || !hex.All(Uri.IsHexDigit)) { score -= 4; continue; }
            score += hex.Length == 2 ? 6 : 4;                                   // 0xaf 这种双位字节最可信
        }
        return score;
    }

    private static int AlnumCount(List<OcrTextWord> line)    {
        int n = 0;
        foreach (var w in line)
            foreach (char c in w.Text)
                if (c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z') n++;
        return n;
    }

    /// <summary>代码里 0/O/Q 常被认错：把 "QOx8d," "Ox8d," 这类还原成 "0x8d,"，普通单词不动。</summary>
    private static string FixHex(string text)
    {
        if (text.IndexOf('x') < 0 && text.IndexOf('X') < 0) return text;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (!char.IsLetterOrDigit(text[i])) { sb.Append(text[i++]); continue; }

            int j = i;
            while (j < text.Length && char.IsLetterOrDigit(text[j])) j++;
            string token = text[i..j];
            sb.Append(NormalizeHexToken(token));
            i = j;
        }
        return sb.ToString();
    }

    private static string NormalizeHexToken(string token)
    {
        string core = token.TrimEnd(',', ';', ':', ')', '}', ']');
        string tail = token[core.Length..];
        int xi = core.IndexOfAny(new[] { 'x', 'X' });
        if (xi <= 0 || xi >= core.Length - 1) return token;

        string prefix = core[..xi];
        string hex = core[(xi + 1)..];
        foreach (char c in prefix)
            if (c is not ('0' or 'O' or 'o' or 'Q')) return token;

        // 十六进制位里常见的形近误认：s→5、o→0、l/i→1、z→2、g/q→9、t→7
        var sb = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (Uri.IsHexDigit(c)) { sb.Append(char.ToLowerInvariant(c)); continue; }
            switch (c)
            {
                case 's': case 'S': sb.Append('5'); break;
                case 'o': case 'O': sb.Append('0'); break;
                case 'l': case 'I': case 'i': sb.Append('1'); break;
                case 'z': case 'Z': sb.Append('2'); break;
                case 'g': case 'G': case 'q': sb.Append('9'); break;
                case 't': case 'T': sb.Append('7'); break;
                default: return token;
            }
        }

        return "0x" + sb + tail;
    }

    /// <summary>英文模型的词要基本落在中文模型的词框里；超出太多说明两边切法不同，宁可不动。</summary>
    private static bool Matches(Rectangle en, Rectangle group)
    {
        var r = Rectangle.Intersect(en, group);
        if (r.Width <= 0 || r.Height <= 0) return false;
        double area = (double)en.Width * en.Height;
        if (area <= 0) return false;
        if ((double)r.Width * r.Height / area < 0.55) return false;

        int tol = Math.Max(2, (int)(en.Height * 0.3));
        return en.Left >= group.Left - tol && en.Right <= group.Right + tol;
    }

    /// <summary>同一处被英文模型切成几段的词直接接回，空格由后面的排版逻辑按坐标补。</summary>
    private static string JoinPieces(List<(int Idx, string Text, Rectangle Rect)> pieces)
    {
        var sb = new StringBuilder();
        foreach (var p in pieces) sb.Append(p.Text);
        return sb.ToString();
    }


    /// <summary>只处理"英文/文件名/路径"这种词：含字母、只有 ASCII 字母数字和 . - _ + # @ % &amp; : / \ ,，避免误伤整句中文。</summary>
    private static bool IsLatinToken(string t)
    {
        if (t.Length < 3 || t.Length > 120) return false;
        int letters = 0;
        foreach (char c in t)
        {
            if (c >= '\u4E00' && c <= '\u9FFF') return false;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') { letters++; continue; }
            if (c is >= '0' and <= '9') continue;
            if (c is '.' or '-' or '_' or '+' or '#' or '@' or '%' or '&' or ':' or '/' or '\\' or ',') continue;
            if (c is '：' or '。' or '．' or '／' or '－' or '，' or '＼') continue;
            return false;
        }
        return letters >= 2;
    }

    /// <summary>把中文模型常吐的全角标点换成半角，便于和英文模型的结果比较。</summary>
    private static string NormalizeToken(string t)
    {
        var sb = new StringBuilder(t.Length);
        foreach (char c in t)
        {
            sb.Append(c switch
            {
                '：' => ':',
                '，' => ',',
                '／' => '/',
                '＼' => '\\',
                '．' => '.',
                '－' => '-',
                _ => c
            });
        }
        return sb.ToString();
    }

    private static bool AcceptFix(string orig, string cand)
    {
        if (cand.Length < 2) return false;
        if (cand.Length < orig.Length * 0.5 || cand.Length > orig.Length * 2) return false;
        bool hasLetter = false;
        foreach (char c in cand)
        {
            if (c > 0x7F) return false;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') hasLetter = true;
        }
        return hasLetter;
    }


    /// <summary>
    /// 结果里汉字很少、拉丁字母很多 → 基本是英文内容，中文模型认不准（l 认成 I、Tool 认成 T00）。
    /// 只数汉字，不数「」这类被误认的中文标点。
    /// </summary>
    private static bool ShouldUseEnglish(string text)
    {
        int han = 0, latin = 0;
        foreach (char c in text)
        {
            if (c >= '\u4E00' && c <= '\u9FFF') han++;
            else if (c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z') latin++;
        }
        return latin >= 6 && han <= Math.Max(2, latin / 10);
    }

    private static Bitmap ScaleUp(Bitmap src, double k)
    {
        var dst = new Bitmap(
            Math.Max(1, (int)Math.Round(src.Width * k)),
            Math.Max(1, (int)Math.Round(src.Height * k)));
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        return dst;
    }

    private static Bitmap ScaleUp(Bitmap src, int k)
    {
        var dst = new Bitmap(src.Width * k, src.Height * k);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        return dst;
    }
}
