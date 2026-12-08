using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using StickyTodo.Notes.Services;
using Point = Avalonia.Point;

namespace StickyTodo.Notes.Views;

/// <summary>
/// 便签预览窗：Markdown 渲染结果 + 三种导出（.md / .html / .txt）。
/// 渲染走 <see cref="MarkdownRenderer"/>，导出走 <see cref="ExportService"/>，都在内存里完成，不联网。
/// </summary>
public sealed class MemoPreviewWindow : Window
{
    private readonly string? _markdown;
    private readonly string _title;
    private readonly TextBlock _document;

    public MemoPreviewWindow(string? markdown, string title)
    {
        _markdown = markdown;
        _title = string.IsNullOrWhiteSpace(title) ? "便签" : title;

        Title = _title + " · 预览";
        Width = 720;
        Height = 640;
        MinWidth = 420;
        MinHeight = 320;
        Background = new SolidColorBrush(Color.Parse("#FFFDFCFA"));
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _document = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            Foreground = new SolidColorBrush(Color.Parse("#FF2F3A30")),
            LineHeight = 21,
        };

        var close = new Button
        {
            Content = "关闭",
            Padding = new Thickness(14, 4, 14, 4),
            Margin = new Thickness(0, 0, 8, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.Parse("#FFE9EFEA")),
            Foreground = new SolidColorBrush(Color.Parse("#FF3E7B4F")),
        };
        close.Click += (_, _) => Close();

        var md = new Button { Content = "导出 .md" };
        var html = new Button { Content = "导出 .html" };
        var txt = new Button { Content = "导出 .txt" };
        foreach (var button in new[] { md, html, txt })
        {
            button.Padding = new Thickness(12, 4, 12, 4);
            button.Margin = new Thickness(8, 0, 0, 0);
            button.CornerRadius = new CornerRadius(6);
            button.BorderThickness = new Thickness(0);
            button.Background = new SolidColorBrush(Color.Parse("#FF3E7B4F"));
            button.Foreground = Brushes.White;
        }

        md.Click += async (_, _) => await ExportAsync(ExportService.ExportFormat.Markdown);
        html.Click += async (_, _) => await ExportAsync(ExportService.ExportFormat.Html);
        txt.Click += async (_, _) => await ExportAsync(ExportService.ExportFormat.Text);

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 0,
        };
        bar.Children.Add(md);
        bar.Children.Add(html);
        bar.Children.Add(txt);
        bar.Children.Add(close);

        var body = new ScrollViewer
        {
            Content = new Border
            {
                Background = Brushes.White,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(22, 18, 22, 18),
                Margin = new Thickness(0, 0, 0, 12),
                Child = _document,
            },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FFF7F8F6")),
            Padding = new Thickness(16, 12, 16, 12),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children =
                {
                    body,
                    bar,
                },
            },
        };

        Grid.SetRow(bar, 1);

        Render(markdown);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    /// <summary>渲染（窗口打开前调用也没问题）。</summary>
    public void Render(string? markdown)
    {
        _document.Inlines?.Clear();
        foreach (var inline in MarkdownRenderer.ToInlines(markdown))
        {
            _document.Inlines?.Add(inline);
        }
    }

    private async Task ExportAsync(ExportService.ExportFormat format)
    {
        var storage = StorageProvider;
        if (storage is null)
        {
            return;
        }

        var safeTitle = string.Concat(_title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出便签",
            SuggestedFileName = safeTitle + ExportService.Extension(format),
            DefaultExtension = ExportService.Extension(format).TrimStart('.'),
            FileTypeChoices = new[]
            {
                new FilePickerFileType(format.ToString()) { Patterns = new[] { "*" + ExportService.Extension(format) } },
            },
        });

        if (file is null)
        {
            return;
        }

        string content = format switch
        {
            ExportService.ExportFormat.Html => ExportService.MemoHtml(_markdown, _title),
            ExportService.ExportFormat.Text => ExportService.MemoText(_markdown),
            _ => ExportService.MemoMarkdown(_markdown),
        };

        try
        {
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteAsync(content);
            Log.Info("[memo] 已导出：" + file.Path.LocalPath);
        }
        catch (Exception ex)
        {
            Log.Warn("[memo] 导出失败：" + ex.Message);
        }
    }
}