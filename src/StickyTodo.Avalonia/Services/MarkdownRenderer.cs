using System.Globalization;
using System.Text;

namespace StickyTodo.Notes.Services;

/// <summary>
/// 便签 Markdown 渲染（Avalonia 版，纯 C# 不跑 JS，基于 TextBlock.Inlines）。
///
/// 支持：ATX 标题、有序/无序列表（含缩进）、引用、围栏代码块、分隔线、管道表格，
/// 行内 粗体 / 斜体 / 删除线 / 行内代码 / 链接；公式与 mermaid 按代码块样式原样展示。
/// 没铺满的部分按普通段落输出，绝不会因为个别语法把整篇吞掉。
/// </summary>
public static class MarkdownRenderer
{
    /// <summary>选项：字号、等宽字体与各级标题缩放。</summary>
    public sealed record Options(
        double FontSize = 13.5,
        string BodyFont = "Microsoft YaHei UI, Segoe UI",
        string MonoFont = "Cascadia Mono, Consolas, Microsoft YaHei UI")
    {
        public static readonly Options Default = new();
    }

    /// <summary>把 Markdown 渲染成一组 Inline，交给 TextBlock.Inlines 用。</summary>
    public static IReadOnlyList<Avalonia.Controls.Documents.Inline> ToInlines(string? markdown, Options? options = null)
    {
        options ??= Options.Default;
        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var inlines = new List<Avalonia.Controls.Documents.Inline>();

        var i = 0;
        var first = true;
        while (i < lines.Length)
        {
            var line = lines[i];

            // 空行
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            if (!first)
            {
                inlines.Add(new Avalonia.Controls.Documents.LineBreak());
            }

            first = false;

            // 围栏代码块 ``` / ~~~
            var fence = FenceText(line);
            if (fence is not null)
            {
                i++;
                var code = new StringBuilder();
                while (i < lines.Length && !string.Equals(lines[i].TrimStart(), fence, StringComparison.Ordinal))
                {
                    if (code.Length > 0)
                    {
                        code.Append('\n');
                    }

                    code.Append(lines[i]);
                    i++;
                }

                i++; // 跳过结束围栏
                var run = new Avalonia.Controls.Documents.Run(code.ToString())
                {
                    FontFamily = new Avalonia.Media.FontFamily(options.MonoFont),
                };
                run.Classes.Add("code");
                inlines.Add(run);
                continue;
            }

            // 分隔线
            if (IsHorizontalRule(line))
            {
                var rule = new Avalonia.Controls.Documents.Run("────────────")
                {
                    FontFamily = new Avalonia.Media.FontFamily(options.MonoFont),
                };
                rule.Classes.Add("hr");
                inlines.Add(rule);
                i++;
                continue;
            }

            // 标题
            if (HeadingLevel(line, out var level, out var headingText))
            {
                AddInlineText(inlines, headingText, options, bold: true, sizeScale: level switch
                {
                    1 => 1.6,
                    2 => 1.35,
                    3 => 1.18,
                    _ => 1.08,
                });
                i++;
                continue;
            }

            // 表格：当前行与下一行都是带 | 的行，且下一行是分隔行
            if (line.Contains('|') && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                i += 2;
                while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    var cells = SplitTableRow(lines[i]);
                    AddInlineText(inlines, string.Join("   │   ", cells), options, mono: false);
                    inlines.Add(new Avalonia.Controls.Documents.LineBreak());
                    i++;
                }

                continue;
            }

            // 引用
            if (line.TrimStart().StartsWith('>'))
            {
                var text = line.TrimStart().TrimStart('>').TrimStart();
                var run = new Avalonia.Controls.Documents.Run("│ ");
                run.Classes.Add("quote");
                inlines.Add(run);
                AddInlineText(inlines, text, options, italic: true);
                i++;
                continue;
            }

            // 列表
            if (ListItem(line, out var indent, out var bullet, out var itemText))
            {
                var pad = new Avalonia.Controls.Documents.Run(new string(' ', 2 * indent) + bullet + " ");
                pad.Classes.Add("bullet");
                inlines.Add(pad);
                AddInlineText(inlines, itemText, options);
                i++;
                continue;
            }

            // 普通段落
            AddInlineText(inlines, line, options);
            i++;
        }

        return inlines;
    }

    /// <summary>渲染成 HTML 片段（导出用）：标题 / 段落 / 列表 / 代码块 / 引用 / 表格。</summary>
    public static string ToHtmlFragment(string? markdown)
    {
        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var html = new StringBuilder();
        var inList = false;
        var inCode = false;
        var inTable = false;
        string? fence = null;
        var codeBuf = new StringBuilder();

        foreach (var line in lines)
        {
            var currentFence = FenceText(line);
            if (currentFence is not null)
            {
                if (!inCode)
                {
                    inCode = true;
                    fence = currentFence;
                    codeBuf.Clear();
                }
                else
                {
                    inCode = false;
                    html.Append("<pre><code>").Append(Escape(codeBuf.ToString())).Append("</code></pre>\n");
                }

                continue;
            }

            if (inCode)
            {
                if (codeBuf.Length > 0)
                {
                    codeBuf.Append('\n');
                }

                codeBuf.Append(line);
                continue;
            }

            if (IsHorizontalRule(line))
            {
                html.Append("<hr />\n");
                continue;
            }

            if (HeadingLevel(line, out var level, out var headingText))
            {
                html.Append($"<h{level}>").Append(InlineToHtml(headingText)).Append($"</h{level}>\n");
                continue;
            }

            if (line.Contains('|') && inTable)
            {
                if (IsTableSeparator(line))
                {
                    continue;
                }

                html.Append("<tr>");
                foreach (var cell in SplitTableRow(line))
                {
                    html.Append("<td>").Append(InlineToHtml(cell)).Append("</td>");
                }

                html.Append("</tr>\n");
                continue;
            }

            if (IsTableSeparator(line))
            {
                inTable = true;
                html.Append("<table>\n");
                continue;
            }

            if (inTable)
            {
                html.Append("</table>\n");
                inTable = false;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                html.Append("<blockquote>").Append(InlineToHtml(line.TrimStart().TrimStart('>').TrimStart()))
                    .Append("</blockquote>\n");
                continue;
            }

            if (ListItem(line, out _, out var bullet, out var itemText))
            {
                if (!inList)
                {
                    inList = true;
                    html.Append("<ul>\n");
                }

                html.Append("<li>")
                    .Append(bullet.Length > 1 ? InlineToHtml(itemText) : InlineToHtml(itemText))
                    .Append("</li>\n");
                continue;
            }

            if (inList)
            {
                html.Append("</ul>\n");
                inList = false;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            html.Append("<p>").Append(InlineToHtml(line)).Append("</p>\n");
        }

        if (inCode)
        {
            html.Append("<pre><code>").Append(Escape(codeBuf.ToString())).Append("</code></pre>\n");
        }

        if (inList)
        {
            html.Append("</ul>\n");
        }

        if (inTable)
        {
            html.Append("</table>\n");
        }

        return html.ToString();
    }

    /// <summary>行内语法：`代码`、**粗体**、*斜体*、~~删除线~~、[文字](链接)，以及 HTML 转义。</summary>
    public static string InlineToHtml(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var html = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];

            if (ch == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    html.Append("<code>").Append(Escape(text.Substring(i + 1, end - i - 1))).Append("</code>");
                    i = end + 1;
                    continue;
                }
            }
            else if (ch == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    html.Append("<strong>").Append(Escape(text.Substring(i + 2, end - i - 2))).Append("</strong>");
                    i = end + 2;
                    continue;
                }
            }
            else if (ch == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    html.Append("<del>").Append(Escape(text.Substring(i + 2, end - i - 2))).Append("</del>");
                    i = end + 2;
                    continue;
                }
            }
            else if (ch == '[')
            {
                var close = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                var end = close > 0 ? text.IndexOf(')', close + 2) : -1;
                if (close > 0 && end > close)
                {
                    var label = text.Substring(i + 1, close - i - 1);
                    var url = text.Substring(close + 2, end - close - 2);
                    html.Append("<a href=\"").Append(Escape(url)).Append("\">").Append(Escape(label)).Append("</a>");
                    i = end + 1;
                    continue;
                }
            }
            else if (ch == '*')
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i)
                {
                    html.Append("<em>").Append(Escape(text.Substring(i + 1, end - i - 1))).Append("</em>");
                    i = end + 1;
                    continue;
                }
            }

            html.Append(Escape(ch.ToString()));
            i++;
        }

        return html.ToString();
    }

    /// <summary>HTML 转义（&amp; &lt; &gt; &quot;）。</summary>
    public static string Escape(string? text) =>
        (text ?? string.Empty)
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;");

    // ---------------- 行内解析 ----------------

    private static void AddInlineText(
        List<Avalonia.Controls.Documents.Inline> inlines,
        string text,
        Options options,
        bool bold = false,
        bool italic = false,
        bool mono = false,
        double sizeScale = 1.0)
    {
        var size = options.FontSize * sizeScale;
        var i = 0;

        void Add(string chunk, bool runBold, bool runItalic, bool runMono, double runSize)
        {
            if (chunk.Length == 0)
            {
                return;
            }

            var run = new Avalonia.Controls.Documents.Run(chunk)
            {
                FontSize = runSize,
                FontWeight = runBold ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal,
                FontStyle = runItalic ? Avalonia.Media.FontStyle.Italic : Avalonia.Media.FontStyle.Normal,
                FontFamily = new Avalonia.Media.FontFamily(runMono ? options.MonoFont : options.BodyFont),
            };

            if (runMono)
            {
                run.Classes.Add("code");
            }

            inlines.Add(run);
        }

        while (i < text.Length)
        {
            var ch = text[i];

            if (ch == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Add(text.Substring(i + 1, end - i - 1), bold, italic, runMono: true, size);
                    i = end + 1;
                    continue;
                }
            }
            else if (ch == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Add(text.Substring(i + 2, end - i - 2), runBold: true, italic, mono, size);
                    i = end + 2;
                    continue;
                }
            }
            else if (ch == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    var run = new Avalonia.Controls.Documents.Run(text.Substring(i + 2, end - i - 2))
                    {
                        TextDecorations = Avalonia.Media.TextDecorations.Strikethrough,
                        FontSize = size,
                    };
                    inlines.Add(run);
                    i = end + 2;
                    continue;
                }
            }
            else if (ch == '[')
            {
                var close = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                var end = close > 0 ? text.IndexOf(')', close + 2) : -1;
                if (close > 0 && end > close)
                {
                    var label = text.Substring(i + 1, close - i - 1);
                    var url = text.Substring(close + 2, end - close - 2);
                    var link = new Avalonia.Controls.Documents.InlineUIContainer
                    {
                        Child = new Avalonia.Controls.TextBlock
                        {
                            Text = label,
                            FontSize = size,
                            [Avalonia.Controls.TextBlock.ForegroundProperty] =
                                Avalonia.Media.Brush.Parse("#FF3E7B4F"),
                            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                        },
                    };

                    if (link.Child is Avalonia.Controls.TextBlock block)
                    {
                        block.PointerPressed += (_, _) => OpenExternal(url);
                        Avalonia.Controls.ToolTip.SetTip(block, url);
                    }

                    inlines.Add(link);
                    i = end + 1;
                    continue;
                }
            }
            else if (ch == '*')
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i)
                {
                    Add(text.Substring(i + 1, end - i - 1), bold, runItalic: true, mono, size);
                    i = end + 1;
                    continue;
                }
            }

            var next = i;
            while (next < text.Length && text[next] != '`' && text[next] != '*' && text[next] != '~' && text[next] != '[')
            {
                next++;
            }

            if (next == i)
            {
                next = i + 1;
            }

            Add(text.Substring(i, next - i), bold, italic, mono, size);
            i = next;
        }
    }

    private static void OpenExternal(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 打不开就算了
        }
    }

    // ---------------- 语法识别 ----------------

    private static string? FenceText(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return "```";
        }

        if (trimmed.StartsWith("~~~", StringComparison.Ordinal))
        {
            return "~~~";
        }

        return null;
    }

    private static bool IsHorizontalRule(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 3)
        {
            return false;
        }

        var ch = trimmed[0];
        if (ch != '-' && ch != '*' && ch != '_')
        {
            return false;
        }

        foreach (var c in trimmed)
        {
            if (c != ch && c != ' ')
            {
                return false;
            }
        }

        return trimmed.Count(c => c == ch) >= 3;
    }

    private static bool HeadingLevel(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        var trimmed = line.TrimStart();
        while (level < trimmed.Length && level < 6 && trimmed[level] == '#')
        {
            level++;
        }

        if (level == 0 || level >= trimmed.Length || trimmed[level] != ' ')
        {
            level = 0;
            return false;
        }

        text = trimmed[(level + 1)..].Trim();
        return true;
    }

    private static bool IsTableSeparator(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 3 || !trimmed.Contains('-'))
        {
            return false;
        }

        foreach (var c in trimmed)
        {
            if (c != '-' && c != '|' && c != ':' && c != ' ')
            {
                return false;
            }
        }

        return true;
    }

    private static string[] SplitTableRow(string line)
    {
        var trimmed = line.Trim().Trim('|');
        return trimmed.Split('|').Select(cell => cell.Trim()).ToArray();
    }

    private static bool ListItem(string line, out int indent, out string bullet, out string text)
    {
        indent = 0;
        bullet = string.Empty;
        text = string.Empty;

        var i = 0;
        while (i < line.Length && line[i] == ' ')
        {
            i++;
        }

        indent = i / 2;

        if (i + 1 < line.Length && (line[i] == '-' || line[i] == '*' || line[i] == '+') && line[i + 1] == ' ')
        {
            bullet = "-";
            text = line[(i + 2)..].Trim();
            return true;
        }

        var j = i;
        while (j < line.Length && char.IsDigit(line[j]))
        {
            j++;
        }

        if (j > i && j + 1 < line.Length && line[j] == '.' && line[j + 1] == ' ')
        {
            bullet = string.Concat(line.AsSpan(i, j - i), ".");
            text = line[(j + 2)..].Trim();
            return true;
        }

        return false;
    }
}