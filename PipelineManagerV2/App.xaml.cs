using System.Windows;
using PipelineManagerV2.Configuration;

namespace PipelineManagerV2;

/// <summary>App entry: load connection settings before the main window opens (StartupUri = StudioShellWindow.xaml; the classic MainWindow stays compiling, reachable via System ▸ Classic window).</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppSettings.Load();
        base.OnStartup(e);   // the DB connectivity gate runs in StudioShellWindow.Loaded, so the window paints first
    }
}
