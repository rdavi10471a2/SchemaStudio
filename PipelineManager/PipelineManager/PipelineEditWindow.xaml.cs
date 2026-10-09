using System.Windows;
using PipelineManager.Models;

namespace PipelineManager;

public partial class PipelineEditWindow : Window
{
    public Pipeline Pipeline { get; }

    public PipelineEditWindow(Pipeline pipeline)
    {
        InitializeComponent();
        Pipeline = pipeline;
        PipelineNameBox.Text = pipeline.PipelineName;
        WorkspaceNameBox.Text = pipeline.WorkspaceName ?? "";
        RunSeqBox.Text = pipeline.RunSeq.ToString();
        EnabledBox.IsChecked = pipeline.Enabled;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = PipelineNameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show("Pipeline name is required.", "Pipeline", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Pipeline.PipelineName = name;
        Pipeline.WorkspaceName = WorkspaceNameBox.Text.Trim();
        Pipeline.RunSeq = int.TryParse(RunSeqBox.Text.Trim(), out var seq) ? seq : 0;
        Pipeline.Enabled = EnabledBox.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
