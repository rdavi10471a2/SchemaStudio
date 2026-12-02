using System;
using System.Windows;
using PipelineManagerV2.Models;

namespace PipelineManagerV2;

/// <summary>Small modal to add/edit a pipeline header (name, workspace, enabled). Edits the passed Pipeline in place;
/// DialogResult is true on Save.</summary>
public partial class PipelineEditWindow : Window
{
    private readonly Pipeline _pipeline;

    public PipelineEditWindow(Pipeline pipeline)
    {
        _pipeline = pipeline;
        InitializeComponent();
        NameText.Text = pipeline.PipelineName;
        WorkspaceText.Text = pipeline.WorkspaceName ?? "";
        EnabledCheck.IsChecked = pipeline.Enabled;
        Title = pipeline.PipelineId == 0 ? "Add pipeline" : "Edit pipeline";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameText.Text?.Trim() ?? "";
        if (name.Length == 0)
        {
            MessageBox.Show("Pipeline name is required.", "Pipeline", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.Equals(name, "New Pipeline", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Give the pipeline a real name — \"New Pipeline\" is just the placeholder.", "Pipeline", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _pipeline.PipelineName = name;
        _pipeline.WorkspaceName = string.IsNullOrWhiteSpace(WorkspaceText.Text) ? null : WorkspaceText.Text.Trim();
        _pipeline.Enabled = EnabledCheck.IsChecked == true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
