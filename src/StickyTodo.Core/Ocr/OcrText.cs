namespace StickyTodo.Core.Ocr;

/// <summary>OCR 识别出的一个四边形框（像素/DIP 坐标；顶点顺序：左上、右上、右下、左下）。</summary>
public readonly record struct OcrBox(
    float X1, float Y1, float X2, float Y2, float X3, float Y3, float X4, float Y4)
{
    public float Left => MathF.Min(MathF.Min(X1, X2), MathF.Min(X3, X4));

    public float Top => MathF.Min(MathF.Min(Y1, Y2), MathF.Min(Y3, Y4));

    public float Right => MathF.Max(MathF.Max(X1, X2), MathF.Max(X3, X4));

    public float Bottom => MathF.Max(MathF.Max(Y1, Y2), MathF.Max(Y3, Y4));

    public float CenterX => (X1 + X2 + X3 + X4) * 0.25f;

    public float CenterY => (Y1 + Y2 + Y3 + Y4) * 0.25f;

    public float Width => Right - Left;

    public float Height => Bottom - Top;

    public bool Contains(float x, float y, float padding = 0f) =>
        x >= Left - padding && x <= Right + padding && y >= Top - padding && y <= Bottom + padding;

    /// <summary>点到矩形框的最近距离（框内为 0）。</summary>
    public float DistanceTo(float x, float y)
    {
        var dx = x < Left ? Left - x : (x > Right ? x - Right : 0f);
        var dy = y < Top ? Top - y : (y > Bottom ? y - Bottom : 0f);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    public OcrBox Scale(float sx, float sy) =>
        new(X1 / sx, Y1 / sy, X2 / sx, Y2 / sy, X3 / sx, Y3 / sy, X4 / sx, Y4 / sy);
}

/// <summary>识别出的一个字符（含一个字的框；空格也算一个字，框是字间空缺）。</summary>
public sealed record OcrChar(string Text, OcrBox Box);

/// <summary>识别出的一行文字。</summary>
public sealed record OcrLine(string Text, OcrBox Box, IReadOnlyList<OcrChar> Chars);

/// <summary>整张截图的 OCR 结果。</summary>
public sealed record OcrDocument(IReadOnlyList<OcrLine> Lines)
{
    public static OcrDocument Empty { get; } = new(Array.Empty<OcrLine>());

    /// <summary>全文（行与行之间用 \n）。</summary>
    public string Text => string.Join("\n", Lines.Select(l => l.Text));

    /// <summary>
    /// 按阅读顺序排好：先按中心高度分行（中心差不超过半个行高的算同一行），行内从左到右。
    /// OCR 引擎输出的顺序本身通常就是阅读顺序，这里再排一遍防多栏/多块时乱序。
    /// </summary>
    public static OcrDocument Create(IEnumerable<OcrLine> lines)
    {
        var all = lines.Where(l => !string.IsNullOrEmpty(l.Text)).ToList();
        if (all.Count <= 1)
        {
            return new OcrDocument(all);
        }

        all.Sort((a, b) => a.Box.CenterY.CompareTo(b.Box.CenterY));

        var ordered = new List<OcrLine>(all.Count);
        var row = new List<OcrLine>();
        var rowCenter = 0f;
        var rowHeight = 0f;

        foreach (var line in all)
        {
            if (row.Count == 0)
            {
                row.Add(line);
                rowCenter = line.Box.CenterY;
                rowHeight = line.Box.Height;
                continue;
            }

            var tolerance = MathF.Max(4f, MathF.Max(rowHeight, line.Box.Height) * 0.5f);
            if (MathF.Abs(line.Box.CenterY - rowCenter) <= tolerance)
            {
                row.Add(line);
                rowCenter = (rowCenter * (row.Count - 1) + line.Box.CenterY) / row.Count;
                rowHeight = MathF.Max(rowHeight, line.Box.Height);
                continue;
            }

            row.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
            ordered.AddRange(row);
            row.Clear();
            row.Add(line);
            rowCenter = line.Box.CenterY;
            rowHeight = line.Box.Height;
        }

        if (row.Count > 0)
        {
            row.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
            ordered.AddRange(row);
        }

        return new OcrDocument(ordered);
    }

    /// <summary>把所有框坐标除以 (sx, sy)（像素 → 覆盖层 DIP）。</summary>
    public OcrDocument Scale(float sx, float sy)
    {
        if (sx <= 0 || sy <= 0)
        {
            return this;
        }

        var lines = new List<OcrLine>(Lines.Count);
        foreach (var line in Lines)
        {
            var chars = new List<OcrChar>(line.Chars.Count);
            foreach (var c in line.Chars)
            {
                chars.Add(c with { Box = c.Box.Scale(sx, sy) });
            }

            lines.Add(line with { Box = line.Box.Scale(sx, sy), Chars = chars });
        }

        return new OcrDocument(lines);
    }
}

/// <summary>字符框的兜底生成：模型没给出字符级坐标时，沿行框均分每个字。</summary>
public static class OcrCharLayout
{
    public static IReadOnlyList<OcrChar> Distribute(string text, OcrBox box)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<OcrChar>();
        }

        var result = new List<OcrChar>(text.Length);
        var n = text.Length;
        for (var i = 0; i < n; i++)
        {
            var t0 = i / (float)n;
            var t1 = (i + 1) / (float)n;

            // 上边 P1→P2、下边 P4→P3 线性插值，得到这个字的四边形
            var x1 = box.X1 + (box.X2 - box.X1) * t0;
            var y1 = box.Y1 + (box.Y2 - box.Y1) * t0;
            var x2 = box.X1 + (box.X2 - box.X1) * t1;
            var y2 = box.Y1 + (box.Y2 - box.Y1) * t1;
            var x4 = box.X4 + (box.X3 - box.X4) * t0;
            var y4 = box.Y4 + (box.Y3 - box.Y4) * t0;
            var x3 = box.X4 + (box.X3 - box.X4) * t1;
            var y3 = box.Y4 + (box.Y3 - box.Y4) * t1;

            result.Add(new OcrChar(text.Substring(i, 1), new OcrBox(x1, y1, x2, y2, x3, y3, x4, y4)));
        }

        return result;
    }
}

/// <summary>
/// OCR 结果上的「在图上选字」：把每行里的字按阅读顺序摊平成一维数组，
/// 拖选就是一段连续下标区间 [Start, End]；跨行时复制出来的文本自动换行。
/// </summary>
public sealed class OcrTextSelector
{
    private readonly OcrDocument _document;
    private readonly OcrChar[] _chars;
    private readonly int[] _lineOfChar;
    private readonly int[] _lineStart;
    private readonly int[] _lineLength;

    public OcrTextSelector(OcrDocument document)
    {
        _document = document;

        var chars = new List<OcrChar>();
        var lineOf = new List<int>();
        var starts = new int[document.Lines.Count];
        var lengths = new int[document.Lines.Count];

        for (var li = 0; li < document.Lines.Count; li++)
        {
            var line = document.Lines[li];
            starts[li] = chars.Count;
            var charList = line.Chars;
            if (charList is null || charList.Count == 0)
            {
                charList = OcrCharLayout.Distribute(line.Text, line.Box);
            }

            lengths[li] = charList.Count;
            foreach (var c in charList)
            {
                chars.Add(c);
                lineOf.Add(li);
            }
        }

        _chars = chars.ToArray();
        _lineOfChar = lineOf.ToArray();
        _lineStart = starts;
        _lineLength = lengths;
    }

    public OcrDocument Document => _document;

    public int Count => _chars.Length;

    public OcrChar this[int index] => _chars[index];

    public int Anchor { get; private set; } = -1;

    public int Focus { get; private set; } = -1;

    public bool HasSelection => Anchor >= 0 && Focus >= 0 && _chars.Length > 0;

    public int Start => HasSelection ? Math.Min(Anchor, Focus) : -1;

    public int End => HasSelection ? Math.Max(Anchor, Focus) : -1;

    /// <summary>选中的字（单位是字符，不含换行）。</summary>
    public int SelectedLength => End - Start + 1;

    /// <summary>给一个图上的点（覆盖层 DIP）找最合适的字下标；没字时返回 -1。</summary>
    public int HitTest(float x, float y)
    {
        if (_chars.Length == 0)
        {
            return -1;
        }

        // 1) 直接点在字框里（外扩 2px 更好点中）
        var best = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < _chars.Length; i++)
        {
            var b = _chars[i].Box;
            if (!b.Contains(x, y, 2f))
            {
                continue;
            }

            var d = MathF.Abs(b.CenterX - x) + (MathF.Abs(b.CenterY - y) * 0.25f);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }

        if (best >= 0)
        {
            return best;
        }

        // 2) 落在某一行带内（允许上下/左右偏出 8px），取该行里最近的字：
        //    拖到行尾/行首/两行之间的空隙都能顺畅落到最近的字上
        var lineBest = -1;
        var lineBestOffset = float.MaxValue;
        for (var li = 0; li < _document.Lines.Count; li++)
        {
            if (_lineLength[li] == 0)
            {
                continue;
            }

            var lb = _document.Lines[li].Box;
            var vertical = lb.Height > lb.Width * 1.2f;
            float offset;
            if (vertical)
            {
                if (x < lb.Left - 8 || x > lb.Right + 8)
                {
                    continue;
                }

                offset = MathF.Abs(lb.CenterX - x);
            }
            else
            {
                if (y < lb.Top - 8 || y > lb.Bottom + 8)
                {
                    continue;
                }

                offset = MathF.Abs(lb.CenterY - y);
            }

            if (offset < lineBestOffset)
            {
                lineBestOffset = offset;
                lineBest = li;
            }
        }

        if (lineBest >= 0)
        {
            var vertical = _document.Lines[lineBest].Box.Height > _document.Lines[lineBest].Box.Width * 1.2f;
            return NearestInLine(lineBest, x, y, byX: !vertical);
        }

        // 3) 离哪个字框最近就选哪个
        best = 0;
        bestDist = float.MaxValue;
        for (var i = 0; i < _chars.Length; i++)
        {
            var d = _chars[i].Box.DistanceTo(x, y);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }

        return best;
    }

    private int NearestInLine(int lineIndex, float x, float y, bool byX)
    {
        var start = _lineStart[lineIndex];
        var len = _lineLength[lineIndex];
        var best = start;
        var bestDist = float.MaxValue;
        var bestCenter = float.MaxValue;
        for (var k = 0; k < len; k++)
        {
            var b = _chars[start + k].Box;
            float d;
            if (byX)
            {
                d = x < b.Left ? b.Left - x : (x > b.Right ? x - b.Right : 0f);
            }
            else
            {
                d = y < b.Top ? b.Top - y : (y > b.Bottom ? y - b.Bottom : 0f);
            }

            var center = MathF.Abs((byX ? b.CenterX : b.CenterY) - (byX ? x : y));
            if (d < bestDist - 0.01f || (MathF.Abs(d - bestDist) <= 0.01f && center < bestCenter))
            {
                bestDist = d;
                bestCenter = center;
                best = start + k;
            }
        }

        return best;
    }

    public bool Begin(float x, float y)
    {
        var hit = HitTest(x, y);
        if (hit < 0)
        {
            return false;
        }

        Anchor = hit;
        Focus = hit;
        return true;
    }

    public void MoveTo(float x, float y)
    {
        if (!HasSelection)
        {
            return;
        }

        var hit = HitTest(x, y);
        if (hit >= 0)
        {
            Focus = hit;
        }
    }

    /// <summary>单击选整行（行内全部字）。</summary>
    public void SelectLineAt(int charIndex)
    {
        if (charIndex < 0 || charIndex >= _chars.Length)
        {
            return;
        }

        var li = _lineOfChar[charIndex];
        var start = _lineStart[li];
        var len = _lineLength[li];
        if (len <= 0)
        {
            return;
        }

        Anchor = start;
        Focus = start + len - 1;
    }

    public void SelectAll()
    {
        if (_chars.Length == 0)
        {
            return;
        }

        Anchor = 0;
        Focus = _chars.Length - 1;
    }

    public void Clear()
    {
        Anchor = -1;
        Focus = -1;
    }

    /// <summary>当前选中的文字；跨行自动换行（行内空格保留）。</summary>
    public string SelectedText
    {
        get
        {
            if (!HasSelection)
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder(End - Start + 8);
            var prevLine = -1;
            for (var i = Start; i <= End; i++)
            {
                var line = _lineOfChar[i];
                if (prevLine >= 0 && line != prevLine)
                {
                    sb.Append('\n');
                }

                sb.Append(_chars[i].Text);
                prevLine = line;
            }

            return sb.ToString();
        }
    }
}
