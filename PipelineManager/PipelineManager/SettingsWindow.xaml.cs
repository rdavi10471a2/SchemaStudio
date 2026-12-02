using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PipelineManager.Configuration;
using PipelineManager.Data;

namespace PipelineManager;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        BronzeTextBox.Text = AppSettings.Current.ConnectionString;
        FabricSqlDbTextBox.Text = AppSettings.Current.FabricSqlDbConnectionString;
        GoldWarehouseTextBox.Text = AppSettings.Current.GoldWarehouseConnectionString;
        SchemaStudioTextBox.Text = AppSettings.Current.SchemaStudioConnectionString;
        FabricSqlDbCatalogTextBox.Text = AppSettings.Current.FabricSqlDbCatalog;
        GoldWarehouseCatalogTextBox.Text = AppSettings.Current.GoldWarehouseCatalog;
        SqlRepoFolderTextBox.Text = AppSettings.Current.SqlRepoFolder;
        ShowStartupChooserCheck.IsChecked = AppSettings.Current.ShowStartupModeChooser;
    }

    private void BrowseSqlRepoFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select the generated-SQL repository folder" };
        var current = SqlRepoFolderTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(current) && System.IO.Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == true)
        {
            SqlRepoFolderTextBox.Text = dialog.FolderName;
        }
    }

    private async void TestBronze_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(BronzeTextBox.Text, BronzeStatus);

    private async void TestFabricSqlDb_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(FabricSqlDbTextBox.Text, FabricSqlDbStatus);

    private async void TestGoldWarehouse_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(GoldWarehouseTextBox.Text, GoldWarehouseStatus);

    private async void TestSchemaStudio_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(SchemaStudioTextBox.Text, SchemaStudioStatus);

    private static async Task TestAsync(string connectionString, TextBlock status)
    {
        status.Foreground = Brushes.Black;
        status.Text = "Testing...";
        try
        {
            await new PipelineRepository(connectionString.Trim()).TestConnectionAsync();
            status.Foreground = Brushes.Green;
            status.Text = "Connection succeeded.";
        }
        catch (Exception ex)
        {
            status.Foreground = Brushes.Red;
            status.Text = "Failed: " + ex.Message;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.SaveConnectionStrings(
            BronzeTextBox.Text.Trim(),
            FabricSqlDbTextBox.Text.Trim(),
            GoldWarehouseTextBox.Text.Trim(),
            SchemaStudioTextBox.Text.Trim(),
            FabricSqlDbCatalogTextBox.Text.Trim(),
            GoldWarehouseCatalogTextBox.Text.Trim(),
            SqlRepoFolderTextBox.Text.Trim(),
            ShowStartupChooserCheck.IsChecked == true);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
