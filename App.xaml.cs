using MicroWinUICore;
using Mile.Xaml;
using Windows.UI.Xaml;

namespace MicroWinUI
{
    sealed partial class App : Application
    {
        public App()
        {
            this.UnhandledException += App_UnhandledException;
            this.ThreadInitialize();
            this.InitializeComponent();
        }

        private void App_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Program.LogAndShowFatalException("XAML.UnhandledException", e.Exception);
            e.Handled = true;
        }

        public void Close()
        {
            this.Exit();
            this.ThreadUninitialize();
        }
    }
}
