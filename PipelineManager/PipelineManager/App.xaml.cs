using System.Windows;
using PipelineManager.Configuration;

namespace PipelineManager;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppSettings.Load();
        base.OnStartup(e);
    }
}
