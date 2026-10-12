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
        WarehouseTextBox.Text = AppSettings.Current.WarehouseConnectionString;
    }

    private async void TestBronze_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(BronzeTextBox.Text, BronzeStatus);

    private async void TestWarehouse_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(WarehouseTextBox.Text, WarehouseStatus);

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
        AppSettings.SaveConnectionStrings(BronzeTextBox.Text.Trim(), WarehouseTextBox.Text.Trim());
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
