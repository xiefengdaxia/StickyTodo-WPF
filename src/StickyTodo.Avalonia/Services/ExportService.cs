using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace StickyTodo.Notes.Services;

/// <summary>便签导出：Markdown / 纯文本 / HTML（带一份最小样式表，双击就能在浏览器里看）。</summary>
public static class ExportService
{
    public enum ExportFormat
    {
        Markdown,
        Text,
        Html,
        Csv,
        Json,
    }

    /// <summary>导出待办时的一行（与 UI 框架无关）。</summary>
    public sealed record TodoExportRow(
        string Id,
        string Title,
        bool IsDone,
        DateTimeOffset? DueAt,
        string? Note,
        IReadOnlyList<string> Tags);

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Html => ".html",
        ExportFormat.Text => ".txt",
        ExportFormat.Csv => ".csv",
        ExportFormat.Json => ".json",
        _ => ".md",
    };

    public static string Filter(ExportFormat format) => format switch
    {
        ExportFormat.Html => "HTML 网页 (*.html)|*.html",
        ExportFormat.Text => "纯文本 (*.txt)|*.txt",
        ExportFormat.Csv => "CSV (*.csv)|*.csv",
        ExportFormat.Json => "JSON (*.json)|*.json",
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

    // ==================== 待办 ====================

    public static string TodosMarkdown(IEnumerable<TodoExportRow> rows)
    {
        var builder = new StringBuilder();
        foreach (var row in rows)
        {
            var title = OneLine(row.Title);
            builder.Append("- ").Append(row.IsDone ? "[x]" : "[ ]").Append(' ');
            builder.Append(title.Length > 0 ? title : "(无标题)");
            if (row.DueAt is { } due)
            {
                builder.Append(" — due ").Append(FormatDue(due));
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    public static string TodosCsv(IEnumerable<TodoExportRow> rows)
    {
        var builder = new StringBuilder();
        builder.Append("标题,状态,截止,备注\n");
        foreach (var row in rows)
        {
            builder.Append(CsvField(row.Title)).Append(',')
                .Append(CsvField(row.IsDone ? "已完成" : "未完成")).Append(',')
                .Append(CsvField(row.DueAt is { } due ? FormatDue(due) : string.Empty)).Append(',')
                .Append(CsvField(row.Note)).Append('\n');
        }

        return builder.ToString();
    }

    public static string TodosJson(IEnumerable<TodoExportRow> rows)
    {
        var payload = rows.Select(row => new
        {
            id = row.Id,
            title = row.Title,
            isDone = row.IsDone,
            dueAt = row.DueAt is { } due ? FormatDue(due) : null,
            note = row.Note,
            tags = row.Tags,
        });

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static string FormatDue(DateTimeOffset due) =>
        due.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string CsvField(string? value)
    {
        var text = value ?? string.Empty;
        if (text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
        {
            return text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string OneLine(string? text) =>
        (text ?? string.Empty).Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

    private static string EnsureTrailingNewline(string? content)
    {
        var text = (content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        return text.EndsWith('\n') ? text : text + "\n";
    }
}