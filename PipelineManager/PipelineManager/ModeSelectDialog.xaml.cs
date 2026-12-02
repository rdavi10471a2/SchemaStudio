using System.Windows;
using PipelineManager.Configuration;

namespace PipelineManager;

/// <summary>
/// Startup chooser: pick which hub PipelineManager opens — the Lakehouse (Spark) hub or the SQL-DB/Warehouse
/// (T-SQL) hub. Remembers the pick as the new default startup mode; "Don't ask again" suppresses the chooser
/// (re-enable it under Settings). Shown by <see cref="App"/> on startup when the chooser is enabled.
/// </summary>
public partial class ModeSelectDialog : Window
{
    public AppStartupMode SelectedMode { get; private set; } = AppStartupMode.Lakehouse;

    public ModeSelectDialog()
    {
        InitializeComponent();
        if (AppSettings.Current.StartupMode == AppStartupMode.SqlWarehouse)
        {
            SqlWarehouseButton.Focus();
        }
        else
        {
            LakehouseButton.Focus();
        }
    }

    private void Lakehouse_Click(object sender, RoutedEventArgs e) => Choose(AppStartupMode.Lakehouse);

    private void SqlWarehouse_Click(object sender, RoutedEventArgs e) => Choose(AppStartupMode.SqlWarehouse);

    private void Choose(AppStartupMode mode)
    {
        SelectedMode = mode;
        // Remember the pick as the new default, and honor "don't ask again".
        AppSettings.SaveStartup(mode, showStartupChooser: DontAskCheck.IsChecked != true);
        DialogResult = true;
        Close();
    }
}
