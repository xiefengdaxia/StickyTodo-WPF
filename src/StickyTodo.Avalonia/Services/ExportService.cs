using System.Text;

namespace StickyTodo.Notes.Services;

/// <summary>便签导出：Markdown / 纯文本 / HTML（带一份最小样式表，双击就能在浏览器里看）。</summary>
public static class ExportService
{
    public enum ExportFormat
    {
        Markdown,
        Text,
        Html,
    }

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Html => ".html",
        ExportFormat.Text => ".txt",
        _ => ".md",
    };

    public static string Filter(ExportFormat format) => format switch
    {
        ExportFormat.Html => "HTML 网页 (*.html)|*.html",
        ExportFormat.Text => "纯文本 (*.txt)|*.txt",
        _ => "Markdown (*.md)|*.md",
    };

    public static string MemoMarkdown(string? content) => EnsureTrailingNewline(content);

    public static string MemoText(string? content) => EnsureTrailingNewline(content);

    public static string MemoHtml(string? content, string? title)
    {
        var name = MarkdownRenderer.Escape(title ?? "便签");
        var body = MarkdownRenderer.ToHtmlFragment(content);
        return $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <title>{{name}}</title>
            <style>
              body { max-width: 860px; margin: 40px auto; padding: 0 20px;
                     font: 15px/1.7 -apple-system, 'Segoe UI', 'Microsoft YaHei', sans-serif;
                     color: #2f3a30; background: #fdfdfb; }
              h1,h2,h3 { color: #3e7b4f; line-height: 1.3; }
              h1 { border-bottom: 2px solid #e5ece6; padding-bottom: 8px; }
              code { font-family: Consolas, 'Cascadia Mono', monospace;
                     background: rgba(62,123,79,.08); padding: 1px 5px; border-radius: 4px; }
              pre { background: #f4f6f4; padding: 14px; border-radius: 8px; overflow: auto; }
              pre code { background: none; padding: 0; }
              blockquote { margin: 0; padding: 4px 16px; border-left: 3px solid #cfe0d2; color: #5d6b60; }
              table { border-collapse: collapse; width: 100%; }
              th, td { border: 1px solid #e1e8e2; padding: 6px 10px; text-align: left; }
              a { color: #3e7b4f; }
              hr { border: none; border-top: 1px solid #e5ece6; margin: 24px 0; }
            </style>
            </head>
            <body>
            {{body}}
            </body>
            </html>
            """;
    }

    private static string EnsureTrailingNewline(string? content)
    {
        var text = (content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        return text.EndsWith('\n') ? text : text + "\n";
    }
}