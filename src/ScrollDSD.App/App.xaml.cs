using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using ScrollDSD.Core.Models;

namespace ScrollDSD.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(args.ExceptionObject?.ToString() ?? "Unknown error");
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            LogCrash(ex.ToString());
            MessageBox.Show("启动失败：\n" + ex.Message, "龙语译坊", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception.ToString());
        e.Handled = true;
        if (MainWindow is MainWindow main)
        {
            main.ShowToast("发生未处理的错误，已写入日志：" + e.Exception.Message, ToastKind.Error);
        }
    }

    private static void LogCrash(string text)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.AppendAllText(AppPaths.LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\n\n", Encoding.UTF8);
        }
        catch { /* logging must never crash the app */ }
    }
}
