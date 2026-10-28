using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PipelineManager.Data;
using PipelineManager.Models;

namespace PipelineManager;

/// <summary>
/// Picks an Excede source table and hosts the shared <see cref="MedallionFlowControl"/> to generate/apply its
/// medallion objects. The left pane is the source-table picker (cross-referenced against what's already in bronze);
/// selecting a table drives the flow strip on the right.
/// </summary>
public partial class AddExcedeToBronzeWindow : Window
{
    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private readonly ObservableCollection<ExcedeTablePick> _items = new();
    private readonly ICollectionView _view;
    private string _filter = "";
    private bool _hideInBronze = true;

    public AddExcedeToBronzeWindow(string connectionString, string excedeDatabase, string fabricConnectionString,
        string goldWarehouseConnectionString, string schemaStudioConnectionString)
    {
        _repo = new PipelineRepository(connectionString);
        _excedeDatabase = excedeDatabase;
        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = FilterRow;

        // InitializeComponent must run after _view exists: the "Hide tables already in bronze" checkbox is
        // IsChecked="True" in XAML, which fires Checked during parsing -- before the rest of the ctor would run.
        InitializeComponent();

        TablesGrid.ItemsSource = _view;
        Flow.Initialize(connectionString, excedeDatabase, fabricConnectionString, goldWarehouseConnectionString, schemaStudioConnectionString);
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>The source table currently selected in the picker, or null. The caller reads this after the dialog
    /// closes to add the chosen table to the pipeline.</summary>
    public string? PickedTable => (TablesGrid.SelectedItem as ExcedeTablePick)?.TableName;

    private bool FilterRow(object obj)
    {
        if (obj is not ExcedeTablePick row)
        {
            return true;
        }

        if (_hideInBronze && row.InBronze)
        {
            return false;
        }

        return _filter.Length == 0
            || row.TableName.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private async Task LoadAsync()
    {
        try
        {
            HeaderText.Text = $"Loading Excede tables from {_excedeDatabase}…";

            var excede = await _repo.GetExcedeTableNamesAsync(_excedeDatabase);
            var bronze = new HashSet<string>(await _repo.GetBronzeTableNamesAsync(), StringComparer.OrdinalIgnoreCase);

            _items.Clear();
            foreach (var name in excede)
            {
                _items.Add(new ExcedeTablePick(name, bronze.Contains(name)));
            }

            _view.Refresh();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            HeaderText.Text = "Load failed: " + ex.Message;
            StatusText.Text = "";
        }
    }

    private void UpdateStatus()
    {
        HeaderText.Text = $"Excede source: {_excedeDatabase}  →  select a table to create its pipeline artifacts (bronze → gold).";
        var total = _items.Count;
        var inBronze = _items.Count(i => i.InBronze);
        StatusText.Text = $"{total} Excede table(s) · {inBronze} already in bronze";
    }

    private void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filter = (sender as TextBox)?.Text ?? "";
        _view?.Refresh();
    }

    private void HideInBronze_Changed(object sender, RoutedEventArgs e)
    {
        _hideInBronze = (sender as CheckBox)?.IsChecked == true;
        _view?.Refresh();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void TablesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        await Flow.ShowTableAsync((TablesGrid.SelectedItem as ExcedeTablePick)?.TableName);
    }
}
