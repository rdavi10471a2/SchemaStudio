using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;

namespace PipelineManagerV2;

/// <summary>
/// Editor for the name-based column exclusion rules (dbo._ExcedeETLColumnFilter). A grid of Expression / Note / Enabled;
/// Save upserts every row and deletes removed ones. DialogResult is true on Save so the caller can reload the rules.
/// </summary>
public partial class ColumnFilterRulesWindow : Window
{
    private readonly PipelineRepository _repo;
    private readonly List<int> _deleted = new();

    public ObservableCollection<ColumnFilterRule> Rules { get; } = new();

    public ColumnFilterRulesWindow(PipelineRepository repo)
    {
        _repo = repo;
        InitializeComponent();
        DataContext = this;
        Loaded += async (_, _) =>
        {
            try
            {
                foreach (var rule in await _repo.GetColumnFiltersAsync())
                {
                    Rules.Add(rule);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Loading exclusion rules failed:\n\n" + ex.Message,
                    "Column exclusion rules", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
    }

    private void Add_Click(object sender, RoutedEventArgs e) =>
        Rules.Add(new ColumnFilterRule { Expression = "", Enabled = true });

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is ColumnFilterRule rule)
        {
            if (rule.FilterId != 0)
            {
                _deleted.Add(rule.FilterId);
            }
            Rules.Remove(rule);
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        RulesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        try
        {
            foreach (var id in _deleted)
            {
                await _repo.DeleteColumnFilterAsync(id);
            }
            _deleted.Clear();

            foreach (var rule in Rules.Where(r => !string.IsNullOrWhiteSpace(r.Expression)))
            {
                await _repo.SaveColumnFilterAsync(rule);
            }

            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Saving exclusion rules failed:\n\n" + ex.Message,
                "Column exclusion rules", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
