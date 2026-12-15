using System;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace M0Probe
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 任何未处理异常都落盘，别让窗口静默变黑
            Application.ThreadException += delegate (object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                Dump("ThreadException", e.Exception);
                MessageBox.Show(e.Exception.ToString(), "M0Probe 崩溃");
            };
            AppDomain.CurrentDomain.UnhandledException += delegate (object sender, UnhandledExceptionEventArgs e)
            {
                Dump("UnhandledException", e.ExceptionObject as Exception);
            };

            try
            {
                Application.Run(new ProbeForm());
            }
            catch (Exception ex)
            {
                Dump("Run", ex);
                MessageBox.Show(ex.ToString(), "M0Probe 启动失败");
            }
        }

        private static void Dump(string stage, Exception ex)
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "crash.log");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("=== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + stage + " ===");
                sb.AppendLine(ex == null ? "(null)" : ex.ToString());
                sb.AppendLine();
                File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
            }
        }
    }
}
