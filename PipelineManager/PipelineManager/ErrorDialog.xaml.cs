using System.Windows;

namespace PipelineManager;

/// <summary>
/// Reusable error popup. Unlike MessageBox it shows the full, multi-line error text (including the
/// inner-exception chain) in a scrollable, selectable box with a Copy button. SQL and Entra auth
/// errors are long and nest the real message in InnerException -- they need to be read and pasted,
/// not truncated into a single line.
/// </summary>
public partial class ErrorDialog : Window
{
    public ErrorDialog()
    {
        InitializeComponent();
    }

    public static void ShowError(Window owner, string title, string header, string detail)
    {
        var dialog = new ErrorDialog
        {
            Title = title,
            Owner = owner
        };
        dialog.HeaderText.Text = header;
        dialog.DetailBox.Text = detail;
        dialog.ShowDialog();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(DetailBox.Text);
        }
        catch
        {
            // Clipboard can be transiently locked by another process -- ignore.
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
