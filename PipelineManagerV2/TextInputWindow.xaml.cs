using System.Windows;

namespace PipelineManagerV2;

/// <summary>
/// Minimal single-field text prompt (title + message + multiline box + OK/Cancel). Used for the standalone
/// "Lock" action to capture the manual-edit reason without opening the full Table Edit dialog.
/// </summary>
public partial class TextInputWindow : Window
{
    /// <summary>The trimmed text the user entered (empty string if they left it blank).</summary>
    public string ResponseText => InputBox.Text.Trim();

    public TextInputWindow(string title, string prompt, string? initial = null)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        InputBox.Text = initial ?? "";
        Loaded += (_, _) => { InputBox.Focus(); InputBox.SelectAll(); };
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
