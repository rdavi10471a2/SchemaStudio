using System.Windows;
using ExcedeDictionaryImporter.Configuration;

namespace ExcedeDictionaryImporter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppSettings.Load();
        base.OnStartup(e);
    }
}
