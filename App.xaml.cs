using System.Windows;

namespace MySamsungManager;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e) => new MainWindow().Show();
}
