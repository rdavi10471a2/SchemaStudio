using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PipelineManager.Data;
using PipelineManager.Services;

namespace PipelineManager;

/// <summary>
/// Previews the generated warehouse objects for one table -- one tab per artifact (the dbo table + its PK, and
/// the staging merge proc) so each is reviewed and can be applied on its own. Each tab has its own Apply button,
/// and "Apply All" runs them in order. Nothing runs against Fabric without the human pressing Apply + confirming.
/// </summary>
public partial class WarehouseScriptWindow : Window
{
    private readonly string _tableName;
    private readonly IReadOnlyList<WarehouseArtifact> _artifacts;
    private readonly string _warehouseConnectionString;

    public WarehouseScriptWindow(string tableName, IReadOnlyList<WarehouseArtifact> artifacts, string warehouseConnectionString)
    {
        InitializeComponent();
        _tableName = tableName;
        _artifacts = artifacts;
        _warehouseConnectionString = warehouseConnectionString;
        HeaderText.Text = $"Ingestion objects for {tableName}  →  review each tab, then Apply (per tab or all).";

        foreach (var artifact in artifacts)
        {
            Tabs.Items.Add(new TabItem { Header = artifact.Title, Content = BuildTab(artifact) });
        }
    }

    private UIElement BuildTab(WarehouseArtifact artifact)
    {
        var applyButton = new Button
        {
            Content = "Apply this tab",
            Width = 130,
            HorizontalAlignment = HorizontalAlignment.Right,
            Tag = artifact
        };
        applyButton.Click += TabApply_Click;

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        actions.Children.Add(applyButton);
        DockPanel.SetDock(actions, Dock.Bottom);

        var box = new TextBox
        {
            Text = string.Join("\nGO\n\n", artifact.Batches) + "\nGO\n",
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var panel = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(actions);
        panel.Children.Add(box);
        return panel;
    }

    private async void TabApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WarehouseArtifact artifact })
        {
            await ApplyAsync(artifact.Batches, artifact.Title);
        }
    }

    private async void ApplyAll_Click(object sender, RoutedEventArgs e)
        => await ApplyAsync(_artifacts.SelectMany(a => a.Batches), "all objects");

    private async Task ApplyAsync(IEnumerable<string> batches, string what)
    {
        if (string.IsNullOrWhiteSpace(_warehouseConnectionString))
        {
            MessageBox.Show("No warehouse connection is configured — set Bronze_WarehouseConnection in Settings.",
                "Apply to Fabric", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show($"Apply {what} for {_tableName} to Fabric now?",
                "Apply to Fabric", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        StatusText.Text = $"Applying {what}...";
        try
        {
            await new WarehouseRepository(_warehouseConnectionString).ApplyAsync(batches);
            StatusText.Text = $"Applied {what}.";
            MessageBox.Show($"{_tableName}: {what} applied.", "Apply to Fabric",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Apply failed.";
            MessageBox.Show("Apply failed:\n\n" + ex.Message, "Apply to Fabric",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
