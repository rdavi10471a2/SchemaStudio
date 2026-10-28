using System.Windows;

namespace PipelineManager;

/// <summary>
/// A modal side-by-side diff (DiffPlex.Wpf) shown before an Apply overwrites an existing object: left is the deployed
/// (current) definition, right is the proposed SQL that Apply will run. Returns true only when the user accepts.
/// </summary>
public partial class DiffDialog : Window
{
    public DiffDialog()
    {
        InitializeComponent();
    }

    /// <summary>Shows the diff modally and returns true if the user clicked "Accept &amp; apply".</summary>
    public static bool Confirm(Window? owner, string title, string deployed, string proposed)
    {
        var dialog = new DiffDialog { Owner = owner };
        dialog.HeaderText.Text = title;
        dialog.DiffView.OldText = deployed ?? "";
        dialog.DiffView.NewText = proposed ?? "";
        return dialog.ShowDialog() == true;
    }

    /// <summary>Read-only comparison: deployed (left) vs the current/generated text (right), with just a Close button --
    /// no apply. Used by the per-tab "Compare to DB".</summary>
    public static void ShowCompare(Window? owner, string title, string deployed, string current)
    {
        var dialog = new DiffDialog { Owner = owner, Title = "Compare to database" };
        dialog.HeaderText.Text = title;
        dialog.SubtitleText.Text = "Left = deployed (database)    •    Right = generated (this tab)";
        dialog.DiffView.OldText = deployed ?? "";
        dialog.DiffView.NewText = current ?? "";
        dialog.AcceptButton.Visibility = Visibility.Collapsed;
        dialog.CancelButton.Content = "Close";
        dialog.ShowDialog();
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
