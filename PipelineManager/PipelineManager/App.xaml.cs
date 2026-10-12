using System;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using PipelineManager.Configuration;

namespace PipelineManager;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Surface every error loudly instead of letting it vanish into a status-bar line. UI-thread
        // exceptions get a dialog and are marked handled so the app keeps running; background/task
        // exceptions are reported too (marshalled back to the UI thread for the dialog).
        DispatcherUnhandledException += (_, args) =>
        {
            ShowError("Unhandled error", args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ShowError("Unobserved background error", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                ShowError("Fatal error", ex);
            }
        };

        AppSettings.Load();
        base.OnStartup(e);
    }

    private static void ShowError(string title, Exception ex)
    {
        void Show()
        {
            var sb = new StringBuilder();
            for (var current = ex; current is not null; current = current.InnerException)
            {
                sb.AppendLine(current.Message);
            }

            sb.AppendLine().AppendLine(ex.ToString());
            MessageBox.Show(sb.ToString(), title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        var dispatcher = Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(Show);
        }
        else
        {
            Show();
        }
    }
}
