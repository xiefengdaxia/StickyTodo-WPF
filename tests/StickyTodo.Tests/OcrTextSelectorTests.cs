using StickyTodo.Core.Ocr;

namespace StickyTodo.Tests;

public class OcrTextSelectorTests
{
    private static OcrBox Rect(float x, float y, float w, float h) =>
        new(x, y, x + w, y, x + w, y + h, x, y + h);

    private static OcrLine Line(string text, float x, float y, float charW, float h)
    {
        var chars = new List<OcrChar>();
        for (var i = 0; i < text.Length; i++)
        {
            chars.Add(new OcrChar(text.Substring(i, 1), Rect(x + i * charW, y, charW, h)));
        }

        return new OcrLine(text, Rect(x, y, text.Length * charW, h), chars);
    }

    [Fact]
    public void Create_OrdersByReadingOrder_TopToBottom_LeftToRight()
    {
        // 故意乱序 + 第二条右侧的短块应排在第一条右边
        var doc = OcrDocument.Create(new[]
        {
            Line("world", 200, 10, 10, 20),
            Line("line2", 10, 60, 10, 20),
            Line("hello", 10, 10, 10, 20),
        });

        Assert.Equal(3, doc.Lines.Count);
        Assert.Equal("hello", doc.Lines[0].Text);
        Assert.Equal("world", doc.Lines[1].Text);
        Assert.Equal("line2", doc.Lines[2].Text);
        Assert.Equal("hello\nworld\nline2", doc.Text);
    }

    [Fact]
    public void DragSelection_PicksContiguousChars_AcrossLinesWithNewline()
    {
        var doc = OcrDocument.Create(new[]
        {
            Line("abcd", 0, 0, 10, 20),
            Line("efgh", 0, 30, 10, 20),
        });
        var selector = new OcrTextSelector(doc);

        Assert.True(selector.Begin(25, 10)); // 'c'
        selector.MoveTo(15, 40);              // 'f'
        Assert.Equal("cd\nef", selector.SelectedText);
        Assert.Equal(4, selector.SelectedLength);

        // 反方向拖（从后往前）也能成区间
        Assert.True(selector.Begin(15, 40)); // 'f'
        selector.MoveTo(25, 10);              // 'c'
        Assert.Equal("cd\nef", selector.SelectedText);
    }

    [Fact]
    public void HitTest_PrefersCharInsideBox_ThenNearestOnLine()
    {
        var doc = OcrDocument.Create(new[]
        {
            Line("abcd", 0, 0, 10, 20),
            Line("efgh", 0, 30, 10, 20),
        });
        var selector = new OcrTextSelector(doc);

        Assert.Equal("b", selector[selector.HitTest(15, 10)].Text);
        Assert.Equal("d", selector[selector.HitTest(85, 10)].Text); // 行尾右侧 → 行内最后一个字
        Assert.Equal("a", selector[selector.HitTest(-30, 2)].Text); // 行首左侧 → 行内第一个字
        Assert.Equal("h", selector[selector.HitTest(500, 45)].Text); // 远处 → 最近的行/字
    }

    [Fact]
    public void SelectLineAt_SelectsWholeLine_AndSelectAllSelectsEverything()
    {
        var doc = OcrDocument.Create(new[]
        {
            Line("abcd", 0, 0, 10, 20),
            Line("efgh", 0, 30, 10, 20),
        });
        var selector = new OcrTextSelector(doc);

        selector.SelectLineAt(6); // 第二行中间
        Assert.Equal("efgh", selector.SelectedText);

        selector.SelectAll();
        Assert.Equal("abcd\nefgh", selector.SelectedText);

        selector.Clear();
        Assert.False(selector.HasSelection);
        Assert.Equal(string.Empty, selector.SelectedText);
    }

    [Fact]
    public void Scale_DividesAllBoxCoordinates()
    {
        var doc = OcrDocument.Create(new[] { Line("ab", 20, 40, 10, 20) });
        var scaled = doc.Scale(2f, 2f);

        Assert.Equal(10, scaled.Lines[0].Box.X1, 3);
        Assert.Equal(20, scaled.Lines[0].Box.Y1, 3);
        Assert.Equal(10, scaled.Lines[0].Chars[0].Box.X1, 3);
        Assert.Equal(5, scaled.Lines[0].Chars[0].Box.Width, 3);
    }

    [Fact]
    public void DocumentWithoutCharBoxes_FallsBackToDistributedChars()
    {
        var line = new OcrLine("abc", Rect(0, 0, 30, 10), Array.Empty<OcrChar>());
        var doc = new OcrDocument(new[] { line });
        var selector = new OcrTextSelector(doc);

        Assert.Equal(3, selector.Count);
        Assert.True(selector.Begin(5, 5));
        selector.MoveTo(25, 5);
        Assert.Equal("abc", selector.SelectedText);
        Assert.Equal(10, selector[1].Box.X1, 3);
    }
}
