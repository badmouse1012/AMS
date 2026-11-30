using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace AMS;

internal static class Program
{
    private static string LogPath => Path.Combine(Path.GetTempPath(), "ams-boot.log");

    private static void Log(string s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff}  {s}{Environment.NewLine}");
        }
        catch { }
    }

    [STAThread]
    private static void Main()
    {
        Log("=== main start ===");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("Unhandled: " + e.ExceptionObject);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log("ThreadException: " + e.Exception);

        try
        {
            using var mutex = new Mutex(true, "AMS.SingleInstance.v1", out var created);
            if (!created)
            {
                Log("already running -> exit");
                MessageBox.Show("AMS 已经在运行了。", "AMS", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Log("before Initialize");
            ApplicationConfiguration.Initialize();
            Log("after Initialize");

            var splash = new SplashForm();
            var main = new MainForm();

            var mainReady = false;
            var splashDone = false;

            void ShowMainIfPossible()
            {
                if (!mainReady || !splashDone || main.Visible) return;
                Log("showing main");
                main.Show();
                main.Activate();
            }

            splash.Finished += (_, _) =>
            {
                Log("splash finished");
                splashDone = true;
                ShowMainIfPossible();
            };

            main.Ready += (_, _) =>
            {
                Log("main ready");
                mainReady = true;
                if (splash.Visible) splash.BeginClose();
                else splashDone = true;
                ShowMainIfPossible();
            };

            main.FormClosed += (_, _) => Application.Exit();

            // create the handle early so DPI and WebView2 parenting are correct
            _ = main.Handle;
            main.Initialize();

            splash.Show();
            Application.Run();
            Log("=== exit ===");
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex);
            MessageBox.Show("AMS 启动失败：" + ex.Message, "AMS", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
