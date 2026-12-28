using MicroWinUI;
using MicroWinUI.Tray;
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

            bool openEditor = false;
            string initialPath = null;
            if (args != null && args.Length > 0)
            {
                if (string.Equals(args[0], "--editor", StringComparison.OrdinalIgnoreCase))
                {
                    openEditor = true;
                    if (args.Length > 1) initialPath = args[1];
                }
                else
                {
                    openEditor = true;
                    initialPath = args[0];
                }
            }

            App app = new();

            using (var context = new TrayApplicationContext(openEditorOnStart: openEditor, initialImagePath: initialPath))
            {
                Application.Run(context);
            }

            app.Close();
        }
    }
}
