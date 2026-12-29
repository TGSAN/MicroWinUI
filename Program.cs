using MicroWinUI;
using MicroWinUI.Tray;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MicroWinUICore
{
    public static class Program
    {
        private static readonly object CrashLogLock = new object();

        [STAThread]
        static void Main(string[] args)
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => LogAndShowFatalException("WinForms.ThreadException", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                LogAndShowFatalException("AppDomain.UnhandledException", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "未知致命异常"));
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogExceptionOnly("TaskScheduler.UnobservedTaskException", e.Exception);
                e.SetObserved();
            };

            ParseLaunchArgs(args, out bool waitRestart, out bool openEditor, out string initialPath, out string[] forwardArgs);

            using (var singleInstance = new SingleInstanceManager())
            {
                if (!singleInstance.TryAcquire(waitTimeoutMs: waitRestart ? 6000 : 0))
                {
                    SingleInstanceManager.TryNotifyPrimaryInstance(forwardArgs);
                    return;
                }

                singleInstance.StartListening();

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                App app = new();

                using (var context = new TrayApplicationContext(
                    openEditorOnStart: openEditor,
                    initialImagePath: initialPath,
                    singleInstance: singleInstance))
                {
                    Application.Run(context);
                }

                app.Close();
            }
        }

        public static void ParseLaunchArgs(
            string[] rawArgs,
            out bool waitRestart,
            out bool openEditor,
            out string initialPath,
            out string[] forwardArgs)
        {
            waitRestart = false;
            openEditor = false;
            initialPath = null;

            var filtered = new System.Collections.Generic.List<string>();
            if (rawArgs != null)
            {
                for (int i = 0; i < rawArgs.Length; i++)
                {
                    string a = rawArgs[i];
                    if (string.IsNullOrEmpty(a)) continue;
                    if (string.Equals(a, "--wait-restart", StringComparison.OrdinalIgnoreCase))
                    {
                        waitRestart = true;
                        continue;
                    }
                    filtered.Add(a);
                }
            }

            forwardArgs = filtered.ToArray();
            if (filtered.Count > 0)
            {
                if (string.Equals(filtered[0], "--editor", StringComparison.OrdinalIgnoreCase))
                {
                    openEditor = true;
                    if (filtered.Count > 1) initialPath = filtered[1];
                }
                else
                {
                    openEditor = true;
                    initialPath = filtered[0];
                }
            }
        }

        public static string LogExceptionOnly(string source, Exception ex)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicroWinUI");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, "crash.log");
                var sb = new StringBuilder();
                sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] OS={Environment.OSVersion.VersionString}");
                sb.AppendLine(ex != null ? ex.ToString() : "(null exception)");
                sb.AppendLine(new string('-', 60));
                lock (CrashLogLock)
                {
                    File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);
                }
                return logPath;
            }
            catch
            {
                return null;
            }
        }

        public static void LogAndShowFatalException(string source, Exception ex)
        {
            string logPath = LogExceptionOnly(source, ex);
            try
            {
                string msg = $"程序遇到未处理异常 ({source})：\n\n{ex?.Message}\n\n{ex?.GetType().FullName}";
                if (!string.IsNullOrEmpty(logPath))
                {
                    msg += $"\n\n详细堆栈已写入：\n{logPath}";
                }
                MessageBox.Show(msg, "MicroWinUI 框架错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
