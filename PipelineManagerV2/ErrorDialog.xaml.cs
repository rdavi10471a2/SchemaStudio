using System.Windows;

namespace PipelineManagerV2;

/// <summary>Shared error dialog: a bold message + a scrollable, copyable detail (the full exception text).</summary>
public partial class ErrorDialog : Window
{
    public ErrorDialog()
    {
        InitializeComponent();
    }

    public static void ShowError(Window? owner, string title, string message, string detail)
    {
        var dialog = new ErrorDialog { Owner = owner, Title = title };
        dialog.MessageText.Text = message;
        dialog.DetailText.Text = detail;
        dialog.ShowDialog();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(DetailText.Text); } catch { /* clipboard contention -- ignore */ }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
