using StickyTodo.Core.Services;

namespace StickyTodo.Tests;

/// <summary>
/// 快捷键文本的解析/规范化：设置里存的就是 "F1"、"Ctrl+Alt+N" 这类文本，
/// 解析失败会回落到默认值，坏数据不能让热键服务整个起不来。
/// </summary>
public sealed class HotKeyGestureTests
{
    [Theory]
    [InlineData("F1", HotKeyModifiers.None, 0x70, "F1")]
    [InlineData("f24", HotKeyModifiers.None, 0x87, "F24")]
    [InlineData("Ctrl+Alt+N", HotKeyModifiers.Control | HotKeyModifiers.Alt, 0x4E, "Ctrl+Alt+N")]
    [InlineData("alt+shift+f2", HotKeyModifiers.Alt | HotKeyModifiers.Shift, 0x71, "Alt+Shift+F2")]
    [InlineData("Win+Shift+9", HotKeyModifiers.Win | HotKeyModifiers.Shift, 0x39, "Shift+Win+9")]
    [InlineData("Control+PrintScreen", HotKeyModifiers.Control, 0x2C, "Ctrl+PrintScreen")]
    public void ParsesAndNormalizes(string text, HotKeyModifiers modifiers, int virtualKey, string expected)
    {
        Assert.True(HotKeyGesture.TryParse(text, out var gesture));
        Assert.Equal(modifiers, gesture.Modifiers);
        Assert.Equal(virtualKey, gesture.VirtualKey);
        Assert.Equal(expected, gesture.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]              // 裸字母会吃掉正常输入
    [InlineData("5")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Foo")]
    [InlineData("F25")]
    public void RejectsUnsafeOrInvalid(string text)
    {
        Assert.False(HotKeyGesture.TryParse(text, out _));
    }

    [Fact]
    public void Normalize_FallsBackForBadValues()
    {
        Assert.Equal(HotKeyGesture.Defaults.Snip, HotKeyGesture.Normalize(null, HotKeyGesture.Defaults.Snip));
        Assert.Equal(HotKeyGesture.Defaults.Snip, HotKeyGesture.Normalize("nonsense", HotKeyGesture.Defaults.Snip));
        Assert.Equal("Ctrl+Alt+N", HotKeyGesture.Normalize(" control + alt + n ", HotKeyGesture.Defaults.NewTodo));
    }

    [Fact]
    public void FormatFromVirtualKey_RejectsUnknownKeys()
    {
        Assert.Null(HotKeyGesture.FormatFromVirtualKey(HotKeyModifiers.Control, 0x02)); // VK_RBUTTON
        Assert.Equal("Ctrl+Alt+N", HotKeyGesture.FormatFromVirtualKey(
            HotKeyModifiers.Control | HotKeyModifiers.Alt, 0x4E));
    }
}