using System;
using System.Windows;
using System.Windows.Threading;

namespace DwmLutGUI
{
    
    
    
    public partial class App
    {
        public static KeyboardListener KListener;
        internal SingleInstance Instance { get; private set; }
        public ThemeSettings Appearance { get; } = new ThemeSettings();

        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

            try
            {
                Instance = new SingleInstance("DwmLutGUI");
                var launch = Instance.StartOrForward(e.Args);
                if (launch != InstanceLaunch.Primary)
                {
                    if (launch == InstanceLaunch.AlreadyRunning)
                        MessageBox.Show("DwmLutGUI is already running in this Windows session.",
                            "Single instance guard", MessageBoxButton.OK, MessageBoxImage.Information);
                    Shutdown(launch == InstanceLaunch.Failed ? 1 : 0);
                    return;
                }

                KListener = new KeyboardListener();
                base.OnStartup(e);
                StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
            }
            catch (Exception ex)
            {
                System.Windows.Forms.MessageBox.Show(
                    "Startup crash:\n\n" + ex.ToString(),
                    "DwmLutGUI Error",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
                Shutdown(1);
            }
        }

        private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            GuiDiag.LogError("DispatcherUnhandledException", e.Exception);
            System.Windows.Forms.MessageBox.Show(
                "Unhandled exception:\n\n" + e.Exception.ToString(),
                "DwmLutGUI Error",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
            e.Handled = true;
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            GuiDiag.LogError("CurrentDomain_UnhandledException", e.ExceptionObject as System.Exception);
            System.Windows.Forms.MessageBox.Show(
                "Fatal exception:\n\n" + e.ExceptionObject.ToString(),
                "DwmLutGUI Fatal Error",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }

        private void App_OnExit(object sender, ExitEventArgs e)
        {
            try
            {
                Appearance.Shutdown();
                KListener?.Dispose();
            }
            finally
            {
                Instance?.Dispose();
            }
        }
    }
}