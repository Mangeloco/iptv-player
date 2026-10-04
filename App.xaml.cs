using System.Windows;

namespace IptvPlayer
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DispatcherUnhandledException += (_, ex) =>
            {
                MessageBox.Show(ex.Exception.Message, "IPTV Player — unexpected error", MessageBoxButton.OK, MessageBoxImage.Warning);
                ex.Handled = true;
            };
        }
    }
}
