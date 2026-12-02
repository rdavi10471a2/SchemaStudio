using System;
using System.Collections.Generic;
using System.Windows;

namespace PipelineManagerV2;

/// <summary>
/// A modal side-by-side diff (DiffPlex.Wpf). <see cref="ShowCompare"/> is the read-only comparison (deployed left vs
/// generated right) used by the per-tab "Compare to deployed"; <see cref="Confirm"/> is the accept-before-apply variant
/// (kept for parity; not wired to Apply today).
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

    /// <summary>Review-before-commit: committed (left) vs this generate (right). Returns true to write + commit.</summary>
    public static bool ConfirmWrite(Window? owner, string title, string committed, string generated)
    {
        var dialog = new DiffDialog { Owner = owner, Title = "Review before commit" };
        dialog.HeaderText.Text = title;
        dialog.SubtitleText.Text = "Left = current repo file    •    Right = this generate (what will be written)";
        dialog.DiffView.OldText = committed ?? "";
        dialog.DiffView.NewText = generated ?? "";
        dialog.AcceptButton.Content = "Write & commit";
        return dialog.ShowDialog() == true;
    }

    /// <summary>One file's before/after in a batch review: the path + its current-repo (left) and generated (right) text.</summary>
    public sealed record DiffPage(string Title, string Left, string Right);

    private IReadOnlyList<DiffPage>? _pages;
    private int _pageIndex;

    /// <summary>
    /// Review-before-commit across MANY files, viewed ONE AT A TIME (Prev/Next) but committed ALL-OR-NOTHING. Returns true
    /// to write + commit the whole set.
    /// </summary>
    public static bool ConfirmBatch(Window? owner, string title, IReadOnlyList<DiffPage> pages, string acceptLabel = "Write & commit")
    {
        var dialog = new DiffDialog { Owner = owner, Title = "Review before deploy" };
        dialog.HeaderText.Text = title;
        dialog.AcceptButton.Content = acceptLabel;
        dialog._pages = pages;
        dialog.PagingBar.Visibility = pages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        dialog.ShowPage(0);
        return dialog.ShowDialog() == true;
    }

    private void ShowPage(int index)
    {
        if (_pages is null || _pages.Count == 0)
        {
            return;
        }
        _pageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        var page = _pages[_pageIndex];
        SubtitleText.Text = $"File {_pageIndex + 1} of {_pages.Count}:  {page.Title}      •      Left = current repo file  ·  Right = this generate";
        DiffView.OldText = page.Left ?? "";
        DiffView.NewText = page.Right ?? "";
        PageLabel.Text = $"{_pageIndex + 1} / {_pages.Count}";
        PrevButton.IsEnabled = _pageIndex > 0;
        NextButton.IsEnabled = _pageIndex < _pages.Count - 1;
    }

    private void Prev_Click(object sender, RoutedEventArgs e) => ShowPage(_pageIndex - 1);

    private void Next_Click(object sender, RoutedEventArgs e) => ShowPage(_pageIndex + 1);

    /// <summary>Read-only comparison: deployed (left) vs the generated text (right), Close only -- used by "Compare to deployed".</summary>
    public static void ShowCompare(Window? owner, string title, string deployed, string current)
    {
        var dialog = new DiffDialog { Owner = owner, Title = "Compare to deployed" };
        dialog.HeaderText.Text = title;
        dialog.SubtitleText.Text = "Left = deployed (database)    •    Right = generated (this tab)";
        dialog.DiffView.OldText = deployed ?? "";
        dialog.DiffView.NewText = current ?? "";
        dialog.AcceptButton.Visibility = Visibility.Collapsed;
        dialog.CancelButton.Content = "Close";
        dialog.ShowDialog();
    }

    // Read-only side-by-side compare with a CUSTOM subtitle (left vs right labels), for comparisons that aren't deployed-vs-generated
    // (e.g. a notebook in Dev on the left vs the same notebook in Test/Prod on the right).
    public static void ShowCompare(Window? owner, string title, string subtitle, string left, string right)
    {
        var dialog = new DiffDialog { Owner = owner, Title = title };
        dialog.HeaderText.Text = title;
        dialog.SubtitleText.Text = subtitle;
        dialog.DiffView.OldText = left ?? "";
        dialog.DiffView.NewText = right ?? "";
        dialog.AcceptButton.Visibility = Visibility.Collapsed;
        dialog.CancelButton.Content = "Close";
        dialog.ShowDialog();
    }

    // Consolidates both panes (deployed + generated) into one plain-text blob on the clipboard -- the diff equivalent of the
    // notebook "Export all cells", for pasting into Notepad / another tool to review in a single window.
    private void CopyText_Click(object sender, RoutedEventArgs e)
    {
        var text = $"{HeaderText.Text}\r\n\r\n"
                 + $"===== DEPLOYED (database) =====\r\n{DiffView.OldText}\r\n\r\n"
                 + $"===== GENERATED (this tab) =====\r\n{DiffView.NewText}\r\n";
        try
        {
            Clipboard.SetText(text);
            CopyTextButton.Content = "Copied ✓";
        }
        catch
        {
            // Clipboard can be transiently locked by another process -- ignore; the user can click again.
        }
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
