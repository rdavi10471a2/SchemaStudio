using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Configuration;
using PipelineManagerV2.Data;

namespace PipelineManagerV2;

/// <summary>
/// Reverse navigator: the shell tree shows pipeline -> tables; this shows the inverse -- every table and which pipeline(s)
/// it belongs to -- so you can answer "what runs this table?" at a glance. Read-only; data from _PipelineTable_Lakehouse.
/// </summary>
public partial class TablesByPipelineWindow : Window
{
    private readonly PipelineRepository _repo;
    private List<Row> _all = new();

    /// <summary>One grid row: a table and the pipeline(s) it is a member of.</summary>
    public sealed record Row(string Table, string Pipelines, int Count);

    public TablesByPipelineWindow()
    {
        _repo = new PipelineRepository(AppSettings.Current.ConnectionString);
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var tables = await _repo.GetTablesLakehouseAsync();
            _all = tables
                .GroupBy(t => t.BronzeTableName, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var pipelines = g.Select(t => t.PipelineName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return new Row(g.Key, string.Join(", ", pipelines), pipelines.Count);
                })
                .OrderBy(r => r.Table, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var pipelineCount = tables.Select(t => t.PipelineName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            HeaderText.Text = $"{_all.Count} table(s) across {pipelineCount} pipeline(s)";
            ApplyFilter();
        }
        catch (Exception ex)
        {
            HeaderText.Text = "Load failed: " + ex.Message;
        }
    }

    private void ApplyFilter()
    {
        var q = (FilterBox.Text ?? "").Trim();
        TablesGrid.ItemsSource = q.Length == 0
            ? _all
            : _all.Where(r =>
                r.Table.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Pipelines.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
