using System.Text;

namespace ScreenshotTool.Services;

/// <summary>OCR 出来的一个词及其在图片里的像素框。</summary>
internal readonly record struct OcrTextWord(string Text, double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Cy => Y + H / 2;
}

/// <summary>
/// 把 OCR 的零碎词按"视觉行"重组成文本。
/// 两个引擎（Windows 中文 / Tesseract 英文）共用这一套，保证输出的换行、缩进、列间距一致。
/// </summary>
internal static class OcrComposer
{
    public static string Compose(IReadOnlyList<OcrTextWord> source)
    {
        var words = source.Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList();
        if (words.Count == 0) return "";

        // 字高用"正常字"统计，逗号句号这类小框会把中位数拉低
        double maxH = words.Max(w => w.H);
        double medH = Median(words.Where(w => w.H >= maxH * 0.45).Select(w => w.H));
        if (medH <= 0) medH = Median(words.Select(w => w.H));

        double medCharW = Median(words.Select(w => w.W / Math.Max(1, w.Text.Length)));
        if (medCharW <= 1) medCharW = Math.Max(1, medH * 0.6);

        // 1) 同一视觉行：纵向中心差不超过半个字高
        double tol = Math.Max(4, medH * 0.55);
        var rows = new List<List<OcrTextWord>>();
        foreach (var w in words.OrderBy(w => w.Cy))
        {
            List<OcrTextWord>? hit = null;
            foreach (var row in rows)
            {
                double cy = row.Sum(x => x.Cy) / row.Count;
                if (Math.Abs(w.Cy - cy) <= tol) { hit = row; break; }
            }
            if (hit is null) rows.Add(new List<OcrTextWord> { w });
            else hit.Add(w);
        }

        // 纯标点行（句号、逗号单独成行）并回纵向最近的实字行
        for (int i = rows.Count - 1; i >= 0 && rows.Count > 1; i--)
        {
            var row = rows[i];
            if (row.Max(w => w.H) >= medH * 0.6) continue;

            double cy = row.Average(w => w.Cy);
            List<OcrTextWord>? best = null;
            double bestD = double.MaxValue;
            foreach (var other in rows)
            {
                if (ReferenceEquals(other, row)) continue;
                double d = Math.Abs(other.Average(w => w.Cy) - cy);
                if (d < bestD) { bestD = d; best = other; }
            }
            if (best is null) continue;
            best.AddRange(row);
            rows.RemoveAt(i);
        }

        rows.Sort((a, b) => a.Min(x => x.Y).CompareTo(b.Min(x => x.Y)));

        // 空行阈值：按实际行距自适应，正常行距不插空行，只有明显加大的段间距才补空行
        var gaps = new List<double>();
        for (int i = 1; i < rows.Count; i++)
            gaps.Add(rows[i].Min(w => w.Y) - rows[i - 1].Max(w => w.Y + w.H));
        double medGap = Median(gaps);
        double blankAt = Math.Max(medGap * 1.45, medH * 0.9);

        // 2) 行内合并，行间按间距补空行
        double baseX = words.Min(w => w.X);
        var sb = new StringBuilder();
        double prevBottom = double.NaN;

        foreach (var row in rows)
        {
            row.Sort((a, b) => a.X.CompareTo(b.X));
            double top = row.Min(w => w.Y);
            double bottom = row.Max(w => w.Y + w.H);

            if (!double.IsNaN(prevBottom) && top - prevBottom > blankAt) sb.Append('\n');
            prevBottom = bottom;

            int indent = (int)Math.Round((row[0].X - baseX) / medCharW);
            sb.Append(' ', Math.Clamp(indent, 0, 25));

            for (int i = 0; i < row.Count; i++)
            {
                var w = row[i];
                if (i > 0)
                {
                    var p = row[i - 1];
                    sb.Append(Separator(p.Text, w.Text, w.X - p.Right, medCharW));
                }
                sb.Append(w.Text);
            }
            sb.Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>两个词之间该补什么：中文之间不留空格，中英交界有缝就补一个空格，英文按间隙补 1~4 个。</summary>
    private static string Separator(string prev, string next, double gap, double charW)
    {
        bool a = IsCjk(prev[^1]);
        bool b = IsCjk(next[0]);

        // 中英/中数交界：字宽大，阈值要小，否则"姓名Name"这种会丢空格
        if (a != b) return gap > charW * 0.15 ? " " : "";

        if (a && b)
        {
            if (gap <= charW * 0.45) return "";
            return gap > charW * 2.5 ? "  " : "";
        }

        if (gap <= charW * 0.15) return "";
        if (gap <= charW * 0.45) return " ";
        int n = (int)Math.Round(gap / charW);
        return new string(' ', Math.Clamp(n, 1, 4));
    }

    private static bool IsCjk(char c) =>
        c >= '\u2E80' && c <= '\u9FFF' ||
        c >= '\uF900' && c <= '\uFAFF' ||
        c >= '\uFF00' && c <= '\uFFEF';

    private static double Median(IEnumerable<double> values)
    {
        var a = values.Where(v => v > 0).OrderBy(v => v).ToArray();
        if (a.Length == 0) return 0;
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }
}
