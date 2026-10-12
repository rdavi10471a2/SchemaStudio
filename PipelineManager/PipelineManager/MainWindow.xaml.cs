using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PipelineManager.Configuration;
using PipelineManager.Data;
using PipelineManager.Models;
using PipelineManager.Services;

namespace PipelineManager;

public partial class MainWindow : Window
{
    public ObservableCollection<Pipeline> Pipelines { get; } = new();
    public ObservableCollection<PipelineTable> Tables { get; } = new();

    private readonly ICollectionView _tablesView;
    private PipelineRepository? _repo;

    public MainWindow()
    {
        InitializeComponent();
        StampBuildInTitle();
        DataContext = this;
        _tablesView = CollectionViewSource.GetDefaultView(Tables);
        _tablesView.Filter = FilterBySelectedPipeline;
        Loaded += async (_, _) => await InitializeAsync();
    }

    /// <summary>Puts the running .exe's build time in the title bar, so a stale build left behind by a
    /// DLL-lock (the app was open during a rebuild) is obvious at a glance instead of being mistaken
    /// for a code bug.</summary>
    private void StampBuildInTitle()
    {
        try
        {
            var path = System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(path))
            {
                Title += $"   (build {System.IO.File.GetLastWriteTime(path):yyyy-MM-dd HH:mm})";
            }
        }
        catch
        {
            // Title stamp is a convenience only; never let it break startup.
        }
    }

    private Pipeline? SelectedPipeline => PipelineList.SelectedItem as Pipeline;

    /// <summary>The detail grid only shows the tables of the pipeline selected on the left.</summary>
    private bool FilterBySelectedPipeline(object obj)
    {
        if (obj is not PipelineTable table)
        {
            return true;
        }

        var pipeline = SelectedPipeline?.PipelineName;
        return !string.IsNullOrEmpty(pipeline) && table.PipelineName == pipeline;
    }

    private async Task InitializeAsync()
    {
        if (!AppSettings.Current.HasConnection)
        {
            OpenSettings();
        }

        if (EnsureRepo())
        {
            await LoadAllAsync();
        }
    }

    private bool EnsureRepo()
    {
        if (!AppSettings.Current.HasConnection)
        {
            StatusText.Text = "No connection configured — open Settings.";
            return false;
        }

        _repo = new PipelineRepository(AppSettings.Current.ConnectionString);
        return true;
    }

    private async Task LoadAllAsync()
    {
        if (_repo is null)
        {
            return;
        }

        try
        {
            StatusText.Text = "Loading...";
            Pipelines.Clear();
            foreach (var pipeline in await _repo.GetPipelinesAsync())
            {
                Pipelines.Add(pipeline);
            }

            Tables.Clear();
            foreach (var table in await _repo.GetTablesAsync())
            {
                Tables.Add(table);
            }

            AddTableCombo.ItemsSource = await _repo.GetBronzeTableNamesAsync();

            if (PipelineList.SelectedItem is null && Pipelines.Count > 0)
            {
                PipelineList.SelectedIndex = 0;
            }

            _tablesView.Refresh();
            StatusText.Text = $"Loaded {Pipelines.Count} pipeline(s), {Tables.Count} table(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Load failed: " + ex.Message;
        }
    }

    private void OpenSettings() => new SettingsWindow { Owner = this }.ShowDialog();

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettings();
        if (EnsureRepo())
        {
            await LoadAllAsync();
        }
    }

    private void PipelineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectedPipelineText.Text = SelectedPipeline?.PipelineName ?? "(none)";
        _tablesView.Refresh();
    }

    // ---- Pipelines (master) ----

    private async void RefreshPipelines_Click(object sender, RoutedEventArgs e)
    {
        if (EnsureRepo())
        {
            await LoadAllAsync();
        }
    }

    private async void AddPipeline_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureRepo())
        {
            return;
        }

        var pipeline = new Pipeline { PipelineName = "New Pipeline", Enabled = true };
        var dialog = new PipelineEditWindow(pipeline) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (Pipelines.Any(p => string.Equals(p.PipelineName, pipeline.PipelineName, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"A pipeline named \"{pipeline.PipelineName}\" already exists -- not added.";
            return;
        }

        try
        {
            await _repo!.SavePipelineAsync(pipeline);
            // Add the saved row (now carrying its new PipelineId) directly -- no full reload, so it
            // appears exactly once and the tables grid isn't disturbed.
            Pipelines.Add(pipeline);
            PipelineList.SelectedItem = pipeline;
            StatusText.Text = $"Added pipeline \"{pipeline.PipelineName}\".";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save pipeline failed: " + ex.Message;
        }
    }

    private async void EditPipeline_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPipeline is not Pipeline pipeline)
        {
            StatusText.Text = "Select a pipeline to edit.";
            return;
        }

        if (!EnsureRepo())
        {
            return;
        }

        var dialog = new PipelineEditWindow(pipeline) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await _repo!.SavePipelineAsync(pipeline);
            // pipeline is already the item in the list and was mutated in place (INotifyPropertyChanged),
            // so just nudge the view for the new name/sort and the header label -- no reload, no duplicate.
            PipelineList.Items.Refresh();
            SelectedPipelineText.Text = pipeline.PipelineName;
            StatusText.Text = $"Updated pipeline \"{pipeline.PipelineName}\".";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save pipeline failed: " + ex.Message;
        }
    }

    private async void DeletePipeline_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPipeline is not Pipeline pipeline)
        {
            return;
        }

        if (!EnsureRepo())
        {
            return;
        }

        var count = pipeline.PipelineId != 0 ? await _repo!.GetTableCountForPipelineAsync(pipeline.PipelineName) : 0;
        var message = count > 0
            ? $"Delete pipeline \"{pipeline.PipelineName}\"? It has {count} table(s), which will keep the name but lose their pipeline."
            : $"Delete pipeline \"{pipeline.PipelineName}\"?";
        if (MessageBox.Show(message, "Delete pipeline", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            if (pipeline.PipelineId != 0)
            {
                await _repo!.DeletePipelineAsync(pipeline.PipelineId);
            }

            Pipelines.Remove(pipeline);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Delete pipeline failed: " + ex.Message;
        }
    }

    // ---- Tables (detail) ----

    private async void SaveTables_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureRepo())
        {
            return;
        }

        try
        {
            StatusText.Text = "Saving tables...";
            foreach (var table in Tables)
            {
                await _repo!.SaveTableAsync(table);
            }

            StatusText.Text = $"Saved {Tables.Count} table(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save tables failed: " + ex.Message;
        }
    }

    private void AddTable_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPipeline is not Pipeline pipeline)
        {
            StatusText.Text = "Select a pipeline first.";
            return;
        }

        var name = (AddTableCombo.Text ?? "").Trim();
        if (name.Length == 0)
        {
            return;
        }

        if (Tables.Any(t => t.PipelineName == pipeline.PipelineName &&
                            string.Equals(t.BronzeTableName, name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"\"{name}\" is already in {pipeline.PipelineName}.";
            return;
        }

        var seq = Tables.Where(t => t.PipelineName == pipeline.PipelineName)
            .Select(t => t.GroupSeq).DefaultIfEmpty(0).Max() + 10;
        Tables.Add(new PipelineTable
        {
            PipelineName = pipeline.PipelineName,
            BronzeTableName = name,
            GroupSeq = seq,
            Enabled = true,
            LoadProc = ProcNaming.LoadProc(name),
            GetChangesProc = ProcNaming.GetChangesProc(name),
            WarehouseTable = ProcNaming.WarehouseTable(name),
            WarehouseMergeProc = ProcNaming.WarehouseMergeProc(name)
        });
        _tablesView.Refresh();
    }

    private async void DeleteTable_Click(object sender, RoutedEventArgs e)
    {
        if (TablesGrid.SelectedItem is not PipelineTable table)
        {
            return;
        }

        if (MessageBox.Show($"Delete table \"{table.BronzeTableName}\" from this pipeline?",
                "Delete table", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (_repo is not null && table.PipelineTableId != 0)
        {
            await _repo.DeleteTableAsync(table.PipelineTableId);
        }

        Tables.Remove(table);
    }

    /// <summary>Checks the selected table's six objects across both connections and pops the result.</summary>
    private async void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (TablesGrid.SelectedItem is not PipelineTable table)
        {
            StatusText.Text = "Select a table to validate.";
            return;
        }

        if (!EnsureRepo())
        {
            return;
        }

        try
        {
            StatusText.Text = $"Validating {table.BronzeTableName}...";

            // Bronze (on-prem): the base table and the on-prem procs.
            var missing = (await _repo!.GetMissingObjectsAsync(
                    new[] { "dbo." + table.BronzeTableName, table.LoadProc, table.GetChangesProc }))
                .Select(n => "Bronze: " + n)
                .ToList();

            // Warehouse (Fabric): the staging/dbo tables and the merge proc.
            var checkedWarehouse = AppSettings.Current.HasWarehouseConnection;
            if (checkedWarehouse)
            {
                var warehouseRepo = new PipelineRepository(AppSettings.Current.WarehouseConnectionString);
                missing.AddRange((await warehouseRepo.GetMissingObjectsAsync(
                        new[] { table.WarehouseTable, table.WarehouseMergeProc }))
                    .Select(n => "Warehouse: " + n));
            }

            if (missing.Count == 0)
            {
                var note = checkedWarehouse
                    ? "All 6 objects exist."
                    : "Bronze objects exist.\n\n(Warehouse connection not set — Fabric-side not checked.)";
                MessageBox.Show($"{table.BronzeTableName}: {note}", "Validation passed",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText.Text = $"{table.BronzeTableName}: OK.";
            }
            else
            {
                MessageBox.Show($"{table.BronzeTableName} — missing:\n\n• " + string.Join("\n• ", missing),
                    "Validation — missing objects", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText.Text = $"{table.BronzeTableName}: {missing.Count} object(s) missing.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Validate failed: " + ex.Message;
        }
    }

    /// <summary>Introspects the selected bronze table and opens the warehouse script preview + Apply window.</summary>
    private async void GenerateWarehouse_Click(object sender, RoutedEventArgs e)
    {
        if (TablesGrid.SelectedItem is not PipelineTable table)
        {
            MessageBox.Show("Select a table row in the grid first.", "Generate Ingestion",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!EnsureRepo())
        {
            MessageBox.Show("No bronze connection is configured — open Settings and set VVG_Bronze.",
                "Generate Ingestion", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            BusyText.Text = $"Introspecting {table.BronzeTableName} and generating ingestion objects…";
            BusyOverlay.Visibility = Visibility.Visible;
            StatusText.Text = $"Introspecting {table.BronzeTableName}...";
            var columns = await _repo!.GetBronzeColumnsAsync(table.BronzeTableName);
            if (columns.Count == 0)
            {
                MessageBox.Show($"No columns found for dbo.{table.BronzeTableName} in the bronze database " +
                    "(check the table exists and that VVG_Bronze points at the right database).",
                    "Generate Ingestion", MessageBoxButton.OK, MessageBoxImage.Warning);
                StatusText.Text = "Ready.";
                return;
            }

            var pk = await _repo.GetBronzePrimaryKeyColumnsAsync(table.BronzeTableName);
            var script = Services.WarehouseCodeGen.Build(table.BronzeTableName, columns, pk);

            BusyOverlay.Visibility = Visibility.Collapsed;   // hide before the modal preview so it isn't dimmed behind it
            new WarehouseScriptWindow(table.BronzeTableName, script.Artifacts,
                AppSettings.Current.WarehouseConnectionString) { Owner = this }.ShowDialog();

            StatusText.Text = $"Generated ingestion objects for {table.BronzeTableName}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Generate ingestion failed.";
            MessageBox.Show("Generate ingestion failed:\n\n" + ex.Message, "Generate Ingestion",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }
}
