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
        LaunchStartupWindow();
    }

    // No StartupUri: we choose which hub opens. Show the mode chooser (unless suppressed), then open the Lakehouse hub
    // or the SQL-DB/Warehouse hub as the application's main window. ShutdownMode is held explicit across the modal
    // chooser so dismissing it doesn't exit the app, then set to close-with-main-window.
    private void LaunchStartupWindow()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var mode = AppSettings.Current.StartupMode;
            if (AppSettings.Current.ShowStartupModeChooser)
            {
                var chooser = new ModeSelectDialog();
                if (chooser.ShowDialog() == true)
                {
                    mode = chooser.SelectedMode;
                }
            }

            Window hub = mode == AppStartupMode.SqlWarehouse
                ? new PipelineManager.MainWindow()
                : new AddExcedeToLakehouseWindow(
                    AppSettings.Current.ConnectionString,
                    PipelineManager.MainWindow.ExcedeDatabaseName,
                    AppSettings.Current.SchemaStudioConnectionString);

            this.MainWindow = hub;
            hub.Show();
        }
        finally
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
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
