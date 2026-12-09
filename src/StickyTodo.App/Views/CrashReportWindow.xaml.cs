using System.Windows;

namespace StickyTodo.App.Views;

/// <summary>
/// 异常报告窗：只放一个只读多行文本框和「复制详情 / 关闭」两个按钮。
/// 来源、消息、完整堆栈、日志路径都写进文本框，一行都不额外铺红。
/// </summary>
public partial class CrashReportWindow : Window
{
    private readonly string _detailText;

    public CrashReportWindow(string source, string message, string detail, string logPath)
    {
        InitializeComponent();

        _detailText = $"来源：{source}\n{message}\n\n{detail}\n\n完整日志：{logPath}";
        Detail.Text = _detailText;
        LogPath.Text = logPath;
        Title = $"StickyTodo · 异常报告（{source}）";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Services.TextClipboard.SetText(_detailText);
        }
        catch (Exception)
        {
            // 剪贴板被占用时忽略：详情本身已经显示在窗口里
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
