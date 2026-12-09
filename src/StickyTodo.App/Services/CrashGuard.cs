using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Serilog;
using StickyTodo.App.Views;
using StickyTodo.Infrastructure;

namespace StickyTodo.App.Services;

/// <summary>
/// 崩溃截获：托管异常统一记日志 + 弹窗展示完整堆栈，不再静默消失。
/// CLR 的 FailFast（Environment.FailFast）无法在进程内截获，因此额外用「正常退出标记」
/// 在下次启动时检测异常退出，并从 Windows 事件日志读出系统记录的堆栈展示出来。
/// </summary>
public static class CrashGuard
{
    private static readonly string CleanMarker = Path.Combine(AppPaths.DataDirectory, "crash-guard.clean");
    private static readonly string StartedMarker = Path.Combine(AppPaths.DataDirectory, "crash-guard.started");
    private static readonly string CrashLog = Path.Combine(AppPaths.LogDirectory, "crash-.log");
    private static readonly object Gate = new();

    public static void Install()
    {
        Application.Current.DispatcherUnhandledException += (_, args) =>
        {
            Report("UI 线程", args.Exception, showWindow: true);
            args.Handled = true; // 尽量让程序继续运行
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception
                     ?? new Exception(args.ExceptionObject?.ToString() ?? "未知异常对象");
            Report("后台线程（进程即将退出）", ex, showWindow: true);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // .NET 4.5+ 不会因它退出，但照样留档；不弹窗避免刷屏
            Report("后台任务（已观察）", args.Exception, showWindow: false);
            args.SetObserved();
        };
    }

    /// <summary>
    /// 启动时检查「上次启动之后」有没有真正崩溃过；只有事件日志里有新崩溃才弹窗。
    /// 正常退出会写 CleanMarker；被强杀/崩溃时没有该标记，但也不一定有系统崩溃事件，
    /// 那种情况不弹窗——避免每次启动都拿几天前的旧事件来报。
    /// </summary>
    public static void CheckPreviousCrash()
    {
        try
        {
            var lastStarted = ReadStartedAt();
            File.WriteAllText(StartedMarker, DateTimeOffset.Now.ToString("O"));

            if (File.Exists(CleanMarker))
            {
                File.Delete(CleanMarker);
                return;
            }

            if (lastStarted is null)
            {
                return;
            }

            var detail = ReadLastDotNetCrash(lastStarted.Value);
            if (string.IsNullOrWhiteSpace(detail))
            {
                return;
            }

            Report(
                "上次异常退出",
                new Exception(detail),
                showWindow: true,
                extraMessage: "程序上次启动后发生过崩溃。以下是 Windows 事件日志记录的错误堆栈：");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[crash] 检查上次崩溃失败");
        }
    }

    private static DateTimeOffset? ReadStartedAt()
    {
        if (!File.Exists(StartedMarker))
        {
            return null;
        }

        return DateTimeOffset.TryParse(File.ReadAllText(StartedMarker), out var value) ? value : null;
    }

    /// <summary>正常退出时写标记，下次启动据此判断是否为异常退出。</summary>
    public static void MarkCleanExit()
    {
        try
        {
            File.WriteAllText(CleanMarker, DateTime.Now.ToString("O"));
        }
        catch (Exception)
        {
            // 退出路径不抛
        }
    }

    private static string? ReadLastDotNetCrash(DateTimeOffset since)
    {
        using var log = new EventLog("Application");
        // 只认「上次启动之后」的事件，且最多往前看 7 天，避免老事件反复弹
        var floor = since.LocalDateTime < DateTime.Now.AddDays(-7)
            ? DateTime.Now.AddDays(-7)
            : since.LocalDateTime;
        var start = Math.Max(0, log.Entries.Count - 400);
        for (var i = log.Entries.Count - 1; i >= start; i--)
        {
            var entry = log.Entries[i];
            if (entry.TimeGenerated < floor)
            {
                break;
            }

            if (entry.EntryType != EventLogEntryType.Error)
            {
                continue;
            }

            if (entry.Source is not (".NET Runtime" or "Application Error"))
            {
                continue;
            }

            var message = entry.Message ?? string.Empty;
            if (!message.Contains("StickyTodo", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            //  Application Error 只有摘要；.NET Runtime 才有完整堆栈
            if (entry.Source == ".NET Runtime")
            {
                return message;
            }
        }

        return null;
    }

    private static void Report(
        string source,
        Exception ex,
        bool showWindow,
        string? extraMessage = null)
    {
        var message = extraMessage is null
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{extraMessage}\n{ex.GetType().Name}: {ex.Message}";
        var detail = $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n来源：{source}\n{message}\n\n{ex}";
        WriteCrashLog(source, detail);

        if (!showWindow)
        {
            return;
        }

        ShowDialog(source, detail);
    }

    private static void WriteCrashLog(string source, string detail)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(CrashLog, $"===== {DateTime.Now:O} [{source}] =====\n{detail}\n\n");
            }
        }
        catch (Exception)
        {
            // 日志写不进去也不能让崩溃处理本身崩掉
        }

        try
        {
            Log.Fatal("[crash] {Source}\n{Detail}", source, detail);
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private static void ShowDialog(string source, string detail)
    {
        try
        {
            var app = Application.Current;
            if (app is null)
            {
                // 后台线程上进程即将退出：起一个独立 STA 线程弹模态框，给用户看完再退出
                var thread = new Thread(() =>
                {
                    try
                    {
                        new CrashReportWindow(source, detail, CrashLog).ShowDialog();
                    }
                    catch (Exception)
                    {
                        // ignore
                    }
                })
                {
                    IsBackground = false,
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                return;
            }

            // 一律异步弹：即使是 UI 线程调用，也不能让模态框卡住 OnStartup/OnExit
            app.Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    try
                    {
                        new CrashReportWindow(source, detail, CrashLog).ShowDialog();
                    }
                    catch (Exception)
                    {
                        // ignore
                    }
                }),
                DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // ignore
        }
    }
}
