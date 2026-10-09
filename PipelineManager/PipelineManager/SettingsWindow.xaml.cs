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
        SilverTextBox.Text = AppSettings.Current.ConnectionString;
        SilverSqlTextBox.Text = AppSettings.Current.SilverSqlConnectionString;
    }

    private async void TestSilver_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(SilverTextBox.Text, SilverStatus);

    private async void TestSilverSql_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(SilverSqlTextBox.Text, SilverSqlStatus);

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
        AppSettings.SaveConnectionStrings(SilverTextBox.Text.Trim(), SilverSqlTextBox.Text.Trim());
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
