using System.Windows;
using System.Windows.Navigation;
using System.Windows.Interop;

namespace DwmLutGUI
{
    public partial class AboutWindow : Window
    {
        public AboutWindow()
        {
            InitializeComponent();
            ((App)Application.Current).Appearance.ApplyTitleBar(new WindowInteropHelper(this).EnsureHandle());
        }

        private void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            var processStartInfo = new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri)
            {
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(processStartInfo);
        }
    }
}