using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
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
    public ObservableCollection<PipelineTableFsql> TablesFsql { get; } = new();

    private readonly ICollectionView _tablesFsqlView;
    private PipelineRepository? _repo;

    private GridLength _navWidth = new(340);
    // Guards the two-way "only one selection drives the flow strip" sync between the pipeline-table grid and the
    // Excede dropdown, so clearing one doesn't re-trigger the other's handler.
    private bool _syncingSelection;

    // Serializes flow-strip loads: only one ShowTableAsync runs at a time, and a rapid follow-up selection is held as
    // the single "pending" request and run next. Stops overlapping loads from interleaving their shared state (column
    // grid + existence badges) so the strip always settles on the current selection.
    private bool _tableLoadBusy;
    private bool _hasPendingLoad;
    private string? _pendingLoadTable;

    // Serializes full reloads (pipelines + tables + Excede list). Overlapping reloads would each Clear() then re-add,
    // duplicating every row -- the cause of a single DB pipeline appearing 2x in the list.
    private bool _loadingAll;
    private bool _reloadRequested;

    /// <summary>Excede source database, reached by three-part name over the same (bronze) connection.</summary>
    internal const string ExcedeDatabaseName = "ExcedeSchema";

    public MainWindow()
    {
        InitializeComponent();
        StampBuildInTitle();
        DataContext = this;
        _tablesFsqlView = CollectionViewSource.GetDefaultView(TablesFsql);
        _tablesFsqlView.Filter = FilterBySelectedPipelineFsql;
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
    private bool FilterBySelectedPipelineFsql(object obj)
    {
        if (obj is not PipelineTableFsql table)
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

    // Launches the Add-Excede-to-Lakehouse window (Spark notebook + DMS02 bronze SQL generation). The lakehouse has no
    // app connection -- it only needs the bronze (control/Excede) connection + the Schema Studio connection (for the
    // curated relationships / flag decode that shape the silver keys).
    private void AddExcedeToLakehouse_Click(object sender, RoutedEventArgs e)
    {
        if (!AppSettings.Current.HasConnection)
        {
            StatusText.Text = "No connection configured — open Settings.";
            return;
        }

        var window = new AddExcedeToLakehouseWindow(
            AppSettings.Current.ConnectionString,
            ExcedeDatabaseName,
            AppSettings.Current.SchemaStudioConnectionString)
        {
            Owner = this
        };
        window.ShowDialog();
    }

    private bool EnsureRepo()
    {
        if (!AppSettings.Current.HasConnection)
        {
            StatusText.Text = "No connection configured — open Settings.";
            return false;
        }

        _repo = new PipelineRepository(AppSettings.Current.ConnectionString);
        FlowControl.Initialize(
            AppSettings.Current.ConnectionString,
            ExcedeDatabaseName,
            AppSettings.Current.FabricSqlDbConnectionString,
            AppSettings.Current.GoldWarehouseConnectionString,
            AppSettings.Current.SchemaStudioConnectionString);
        return true;
    }

    // Pipeline CRUD targets the Fabric SQL DB control tables (_Pipeline_FSQL / _PipelineTable_FSQL).
    private Task SaveCurrentPipelineAsync(Pipeline pipeline) => _repo!.SavePipelineFsqlAsync(pipeline);

    private Task DeleteCurrentPipelineAsync(int pipelineId) => _repo!.DeletePipelineFsqlAsync(pipelineId);

    private Task<int> CurrentTableCountAsync(string pipelineName) => _repo!.GetTableCountForPipelineFsqlAsync(pipelineName);

    private async Task LoadAllAsync()
    {
        if (_repo is null)
        {
            return;
        }

        // Serialize reloads: if one is already running, just ask it to run once more when it finishes. Two interleaving
        // reloads would each Clear() then re-add, leaving every row twice (e.g. one DB pipeline showing up 2x).
        if (_loadingAll)
        {
            _reloadRequested = true;
            return;
        }

        _loadingAll = true;
        try
        {
            do
            {
                _reloadRequested = false;
                await LoadAllCoreAsync();
            }
            while (_reloadRequested);
        }
        finally
        {
            _loadingAll = false;
        }
    }

    private async Task LoadAllCoreAsync()
    {
        if (_repo is null)
        {
            return;
        }

        try
        {
            StatusText.Text = "Loading...";

            Pipelines.Clear();
            foreach (var pipeline in await _repo.GetPipelinesFsqlAsync())
            {
                Pipelines.Add(pipeline);
            }

            TablesFsql.Clear();
            foreach (var table in await _repo.GetTablesFsqlAsync())
            {
                TablesFsql.Add(table);
            }

            var bronzeSet = new HashSet<string>(await _repo.GetBronzeTableNamesAsync(), StringComparer.OrdinalIgnoreCase);
            ExcedeTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(ExcedeDatabaseName))
                .Select(n => new ExcedeTablePick(n, bronzeSet.Contains(n)))
                .ToList();

            if (PipelineList.SelectedItem is null && Pipelines.Count > 0)
            {
                PipelineList.SelectedIndex = 0;
            }

            _tablesFsqlView.Refresh();
            StatusText.Text = $"Loaded {Pipelines.Count} pipeline(s), {TablesFsql.Count} table(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Load failed: " + ex.Message;
        }
    }

    private void OpenSettings() => new SettingsWindow { Owner = this }.ShowDialog();

    // The single entry point every selection change uses to drive the flow strip. One load runs at a time; a request
    // that arrives while a load is in flight is kept as the latest-pending one and run when the current finishes, so
    // quick back-to-back selections can't overlap and the strip always ends on the most recent selection.
    private async Task LoadFlowTableAsync(string? tableName)
    {
        if (_tableLoadBusy)
        {
            _pendingLoadTable = tableName;
            _hasPendingLoad = true;
            return;
        }

        _tableLoadBusy = true;
        try
        {
            await FlowControl.ShowTableAsync(tableName);
            while (_hasPendingLoad)
            {
                _hasPendingLoad = false;
                await FlowControl.ShowTableAsync(_pendingLoadTable);
            }
        }
        finally
        {
            _tableLoadBusy = false;
        }
    }

    // The work-area dropdown picks ANY Excede source table to define/generate -- it drives the one flow strip just like
    // selecting a pipeline table does. Selecting here clears the pipeline-table selection so only one is active.
    // The Excede dropdown loads a table only when a choice is COMMITTED -- picking from the list (DropDownClosed) or
    // pressing Enter -- NOT on every type-ahead keystroke, which would introspect a half-typed table each time.
    private void ExcedeTableCombo_DropDownClosed(object sender, EventArgs e) => CommitExcedeSelection();

    private void ExcedeTableCombo_KeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            CommitExcedeSelection();
        }
    }

    private async void CommitExcedeSelection()
    {
        if (_syncingSelection || ExcedeTableCombo.SelectedItem is not ExcedeTablePick pick)
        {
            return;
        }

        _syncingSelection = true;
        TablesGridFsql.SelectedItem = null;
        _syncingSelection = false;

        UpdateAddButtonState();
        ObjectNamesBox.Text = BuildObjectNamesDetail(pick.TableName);
        TableInPipelinesText.Text = BuildInPipelinesText(pick.TableName);
        await LoadFlowTableAsync(pick.TableName);
    }

    private async void RefreshExcede_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureRepo())
        {
            return;
        }

        try
        {
            var bronzeSet = new HashSet<string>(await _repo!.GetBronzeTableNamesAsync(), StringComparer.OrdinalIgnoreCase);
            ExcedeTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(ExcedeDatabaseName))
                .Select(n => new ExcedeTablePick(n, bronzeSet.Contains(n)))
                .ToList();
            StatusText.Text = "Excede table list refreshed.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Excede refresh failed: " + ex.Message;
        }
    }

    // Collapse/expand the left pipelines pane, giving the flow strip the full width when hidden.
    private void ToggleNav_Click(object sender, RoutedEventArgs e)
    {
        if (NavColumn.Width.Value <= 0)
        {
            NavColumn.MinWidth = 260;
            NavColumn.Width = _navWidth.Value > 0 ? _navWidth : new GridLength(340);
            NavSplitter.Visibility = Visibility.Visible;
            ToggleNavButton.Content = "«";   // «
        }
        else
        {
            _navWidth = NavColumn.Width;
            NavColumn.MinWidth = 0;
            NavColumn.Width = new GridLength(0);
            NavSplitter.Visibility = Visibility.Collapsed;
            ToggleNavButton.Content = "»";   // »
        }
    }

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
        _tablesFsqlView.Refresh();
        // Changing pipeline clears the table selection; blank the flow pane + detail until a table is picked.
        _ = LoadFlowTableAsync(null);
        ObjectNamesBox.Text = "";
        TableInPipelinesText.Text = "";
        UpdateAddButtonState();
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
            await SaveCurrentPipelineAsync(pipeline);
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
            await SaveCurrentPipelineAsync(pipeline);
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

        var count = pipeline.PipelineId != 0 ? await CurrentTableCountAsync(pipeline.PipelineName) : 0;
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
                await DeleteCurrentPipelineAsync(pipeline.PipelineId);
            }

            Pipelines.Remove(pipeline);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Delete pipeline failed: " + ex.Message;
        }
    }

    // ---- Fabric SQL DB tables (detail) ----

    // "Add to pipeline": puts the table selected in the Excede dropdown into the selected pipeline's run list (a
    // membership row). Defining a table (dropdown + Generate/Apply) and adding it to a pipeline are now two explicit
    // steps -- this button is the second one.
    private void AddToPipeline_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPipeline is not Pipeline pipeline)
        {
            StatusText.Text = "Select a pipeline first.";
            return;
        }
        if (ExcedeTableCombo.SelectedItem is not ExcedeTablePick pick)
        {
            StatusText.Text = "Pick an Excede table first.";
            return;
        }

        var row = AddTableRow(pipeline, pick.TableName);
        if (row is not null)
        {
            _syncingSelection = true;
            ExcedeTableCombo.SelectedItem = null;
            _syncingSelection = false;
            TablesGridFsql.SelectedItem = row;
            TablesGridFsql.ScrollIntoView(row);
            StatusText.Text = $"Added {pick.TableName} to {pipeline.PipelineName} — click Save to persist.";
        }
        UpdateAddButtonState();
    }

    // Enables "Add to pipeline" only when a dropdown table + a pipeline are selected and that table isn't a member yet.
    // The tooltip always explains the current state -- including WHY it's disabled -- so a selected pipeline table (now
    // mirrored into the dropdown) reads as "already in <pipeline>" instead of looking inexplicably dead.
    private void UpdateAddButtonState()
    {
        var pick = ExcedeTableCombo.SelectedItem as ExcedeTablePick;
        var pipeline = SelectedPipeline;
        var alreadyMember = pick is not null && pipeline is not null &&
            TablesFsql.Any(t => t.PipelineName == pipeline.PipelineName &&
                                string.Equals(t.BronzeTableName, pick.TableName, StringComparison.OrdinalIgnoreCase));

        AddToPipelineButton.IsEnabled = pick is not null && pipeline is not null && !alreadyMember;
        AddToPipelineButton.ToolTip =
            pick is null ? "Pick an Excede table first."
            : pipeline is null ? "Select a pipeline first."
            : alreadyMember ? $"{pick.TableName} is already in {pipeline.PipelineName}."
            : $"Add {pick.TableName} to {pipeline.PipelineName}'s run list.";
    }

    // Points the Excede dropdown at a table by name (or clears it). Used to mirror the pipeline-table grid selection
    // into the dropdown so the top row always reflects the table on screen. Caller sets _syncingSelection to stop the
    // dropdown's own SelectionChanged from clearing the grid back.
    private void SetDropdownToTable(string? tableName)
    {
        if (string.IsNullOrEmpty(tableName))
        {
            ExcedeTableCombo.SelectedItem = null;
            return;
        }

        var picks = ExcedeTableCombo.ItemsSource as IEnumerable<ExcedeTablePick>;
        ExcedeTableCombo.SelectedItem = picks?.FirstOrDefault(p =>
            string.Equals(p.TableName, tableName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds a bronze table to the pipeline as a control-table row (object names derived by ProcNaming), or
    /// returns the existing row if it is already a member. Does not persist -- Save writes the rows.</summary>
    private PipelineTableFsql? AddTableRow(Pipeline pipeline, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return null;
        }

        var existing = TablesFsql.FirstOrDefault(t => t.PipelineName == pipeline.PipelineName &&
            string.Equals(t.BronzeTableName, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var seq = TablesFsql.Where(t => t.PipelineName == pipeline.PipelineName)
            .Select(t => t.GroupSeq).DefaultIfEmpty(0).Max() + 10;
        var row = new PipelineTableFsql
        {
            PipelineName = pipeline.PipelineName,
            PipelineId = pipeline.PipelineId,
            BronzeTableName = name,
            GroupSeq = seq,
            Enabled = true,
            Dms02LoadProc = ProcNaming.LoadProc(name),
            Dms02GetChangesProc = ProcNaming.GetChangesProc(name),
            SqlStagingTable = ProcNaming.FabricStagingTable(name),
            SqlBronzeTable = ProcNaming.FabricBronzeTable(name),
            SqlBronzeMergeProc = ProcNaming.FabricMergeProc(name),
            SqlSilverMergeProc = ProcNaming.SilverMergeProc(name),
            SqlSilverGetChangesProc = ProcNaming.SilverGetChangesProc(name),
            GoldStagingTable = ProcNaming.GoldStagingTable(name),
            GoldTable = ProcNaming.GoldTable(name),
            GoldMergeWHProc = ProcNaming.GoldMergeWHProc(name)
        };
        TablesFsql.Add(row);
        _tablesFsqlView.Refresh();
        return row;
    }

    // Lists the objects each stage touches for a table, for the "Object names (detail)" expander in the nav pane.
    private static string BuildObjectNamesDetail(string table)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DMS02 Bronze:");
        sb.AppendLine("    dbo." + table);
        sb.AppendLine("    " + ProcNaming.LoadProc(table));
        sb.AppendLine("    " + ProcNaming.GetChangesProc(table));
        sb.AppendLine();
        sb.AppendLine("SQL DB Bronze:");
        sb.AppendLine("    " + ProcNaming.FabricStagingTable(table));
        sb.AppendLine("    " + ProcNaming.FabricBronzeTable(table));
        sb.AppendLine("    " + ProcNaming.FabricMergeProc(table));
        sb.AppendLine();
        sb.AppendLine("Silver:");
        sb.AppendLine("    " + ProcNaming.SilverTable(table));
        sb.AppendLine("    " + ProcNaming.SilverMergeProc(table));
        sb.AppendLine("    " + ProcNaming.SilverGetChangesProc(table));
        sb.AppendLine();
        sb.AppendLine("Gold Warehouse:");
        sb.AppendLine("    " + ProcNaming.GoldStagingTable(table));
        sb.AppendLine("    " + ProcNaming.GoldTable(table));
        sb.AppendLine("    " + ProcNaming.GoldMergeWHProc(table));
        return sb.ToString().TrimEnd();
    }

    private async void DeleteTableFsql_Click(object sender, RoutedEventArgs e)
    {
        if (TablesGridFsql.SelectedItem is not PipelineTableFsql table)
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
            await _repo.DeleteTableFsqlAsync(table.PipelineTableId);
        }

        TablesFsql.Remove(table);
        UpdateAddButtonState();
    }

    private async void SaveTablesFsql_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureRepo())
        {
            return;
        }

        try
        {
            StatusText.Text = "Saving tables...";
            foreach (var table in TablesFsql)
            {
                await _repo!.SaveTableFsqlAsync(table);
            }

            StatusText.Text = $"Saved {TablesFsql.Count} table(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save tables failed: " + ex.Message;
        }
    }

    /// <summary>Selecting a table drives the flow pane: it loads the table's columns and refreshes the medallion
    /// stages + existence badges for that name. The per-stage object names / SQL are the on-demand "detail".</summary>
    private async void TablesGridFsql_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection)
        {
            return;
        }

        var table = TablesGridFsql.SelectedItem as PipelineTableFsql;
        // Mirror the grid selection into the dropdown so the top row always shows the table on screen -- no blank/dead
        // state. "Add to pipeline" then self-disables because that table is already a member (see UpdateAddButtonState),
        // and picking any other table from the dropdown clears this grid row to switch the strip.
        _syncingSelection = true;
        SetDropdownToTable(table?.BronzeTableName);
        _syncingSelection = false;

        UpdateAddButtonState();
        ObjectNamesBox.Text = table is null ? "" : BuildObjectNamesDetail(table.BronzeTableName);
        TableInPipelinesText.Text = table is null ? "" : BuildInPipelinesText(table.BronzeTableName);
        await LoadFlowTableAsync(table?.BronzeTableName);
    }

    // Other pipelines that also include this table (excluding the selected one, which the header already names).
    // Empty when the table is only in the current pipeline -- avoids echoing the header.
    private string BuildInPipelinesText(string tableName)
    {
        var current = SelectedPipeline?.PipelineName;
        var others = TablesFsql
            .Where(t => string.Equals(t.BronzeTableName, tableName, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.PipelineName)
            .Where(n => !string.Equals(n, current, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n)
            .ToList();
        return others.Count == 0 ? "" : "Also in: " + string.Join(", ", others);
    }
}
