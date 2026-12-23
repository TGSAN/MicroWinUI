using MicroWinUI;
using System;
using System.Windows.Forms;

namespace MicroWinUICore
{
    public static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string initialPath = (args != null && args.Length > 0) ? args[0] : null;

            App app = new();

            var window = new IslandWindow();
            window.Content = new MainPage(window, initialPath);
            window.ClientSize = new System.Drawing.Size(1280, 720);
            window.Text = "MicroWinUI HDR 图像编辑器";
            window.ShowIcon = false;

            Application.Run(window);

            app.Close();
        }
    }
}
