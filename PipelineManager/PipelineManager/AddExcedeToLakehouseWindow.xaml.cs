using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Data.SqlClient;
using PipelineManager.Configuration;
using PipelineManager.Data;
using PipelineManager.Models;
using PipelineManager.Services;
using SchemaStudio.Data.Repositories;

namespace PipelineManager;

/// <summary>
/// Defines Fabric LAKEHOUSE pipelines and generates each table's lakehouse artifacts. Mirrors the main pipeline page:
/// the left pane lists lakehouse pipelines (dbo._Pipeline_Lakehouse) over their member tables
/// (dbo._PipelineTable_Lakehouse); the work area picks ANY Excede source table from a dropdown and generates its Spark
/// notebook (<see cref="LakehouseSparkCodeGen"/>) plus the DMS02 bronze SQL (<see cref="BronzeCodeGen.Build"/>, reused
/// unchanged). "Add to pipeline" puts the selected table into the selected pipeline's run list. Generation output is
/// read-only for copy/paste -- nothing is applied to the lakehouse from here (only Spark can write it). The plan
/// assembly (columns, PK, merged FKs, surrogate keys, exclusions, date/lookback) mirrors MedallionFlowControl so the
/// lakehouse silver keys match the Base View Creator.
/// </summary>
public partial class AddExcedeToLakehouseWindow : Window
{
    private const string NoDateOption = "(none — full table)";
    private const string BinaryExcludeNote = "Binary LOB — kept in bronze only, not surfaced to silver.";

    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private readonly string _schemaStudioConnectionString;
    private readonly string _bronzeDatabase;

    public ObservableCollection<Pipeline> Pipelines { get; } = new();
    public ObservableCollection<PipelineTableLakehouse> TablesLakehouse { get; } = new();
    private readonly ICollectionView _tablesView;

    private string? _currentTable;
    private List<BronzeColumn> _columns = new();
    private List<ExcedeColumnChoice> _columnChoices = new();   // editable Include/Note per source column, shared via _ExcedeETLColumn
    private string _savedChoiceBaseline = "";                  // fingerprint of the last loaded/saved selections (dirty check)

    // Guards the two-way "only one selection drives the work area" sync between the pipeline-table grid and the Excede
    // dropdown, so clearing one doesn't re-trigger the other's handler.
    private bool _syncingSelection;

    public AddExcedeToLakehouseWindow(string connectionString, string excedeDatabase, string schemaStudioConnectionString)
    {
        _repo = new PipelineRepository(connectionString);
        _excedeDatabase = excedeDatabase ?? "";
        _schemaStudioConnectionString = schemaStudioConnectionString ?? "";
        _bronzeDatabase = string.IsNullOrWhiteSpace(connectionString)
            ? ""
            : new SqlConnectionStringBuilder(connectionString).InitialCatalog;

        InitializeComponent();
        DataContext = this;
        _tablesView = CollectionViewSource.GetDefaultView(TablesLakehouse);
        _tablesView.Filter = FilterBySelectedPipeline;

        LookbackCombo.ItemsSource = BronzeCodeGen.LookbackOptions;
        LookbackCombo.SelectedValue = BronzeCodeGen.DefaultLookback;
        Loaded += async (_, _) =>
        {
            if (!AppSettings.Current.HasConnection)
            {
                HeaderText.Text = "No connection configured — open Settings to set the VVG_Bronze connection.";
                return;
            }

            await LoadAllAsync();
        };
    }

    // Opens the connections Settings. If the bronze connection changed (e.g. first-run setup), relaunch this hub with
    // the new settings so its data loads -- simpler and safer than rebuilding the readonly repo/fields in place.
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var before = AppSettings.Current.ConnectionString;
        new SettingsWindow { Owner = this }.ShowDialog();
        if (AppSettings.Current.ConnectionString == before)
        {
            return;
        }

        var fresh = new AddExcedeToLakehouseWindow(
            AppSettings.Current.ConnectionString,
            _excedeDatabase,
            AppSettings.Current.SchemaStudioConnectionString);
        Application.Current.MainWindow = fresh;
        fresh.Show();
        Close();
    }

    // Collapses / restores the left pipelines panel so the generated-code pane can use the full window width.
    private GridLength _leftColumnWidth = new(360);
    private void ToggleLeftPanel_Click(object sender, RoutedEventArgs e)
    {
        if (LeftColumn.Width.Value > 0)
        {
            _leftColumnWidth = LeftColumn.Width;
            LeftColumn.MinWidth = 0;
            LeftColumn.Width = new GridLength(0);
            LeftPanel.Visibility = Visibility.Collapsed;
            LeftSplitter.Visibility = Visibility.Collapsed;
            ToggleLeftButton.Content = "»";
            ToggleLeftButton.ToolTip = "Show the pipelines panel";
        }
        else
        {
            LeftColumn.MinWidth = 220;
            LeftColumn.Width = _leftColumnWidth.Value > 0 ? _leftColumnWidth : new GridLength(360);
            LeftPanel.Visibility = Visibility.Visible;
            LeftSplitter.Visibility = Visibility.Visible;
            ToggleLeftButton.Content = "«";
            ToggleLeftButton.ToolTip = "Hide the pipelines panel";
        }
    }

    private Pipeline? SelectedPipeline => PipelineList.SelectedItem as Pipeline;

    // The tables grid only shows the tables of the pipeline selected on the left.
    private bool FilterBySelectedPipeline(object obj)
    {
        if (obj is not PipelineTableLakehouse table)
        {
            return true;
        }

        var pipeline = SelectedPipeline?.PipelineName;
        return !string.IsNullOrEmpty(pipeline) && table.PipelineName == pipeline;
    }

    // Loads pipelines + their tables + the Excede dropdown list (flagging which tables already exist in bronze).
    private async Task LoadAllAsync()
    {
        try
        {
            StatusText.Text = "Loading…";
            HeaderText.Text = $"Lakehouse pipelines over Excede source: {_excedeDatabase}  →  pick a pipeline, then an Excede table to generate.";

            Pipelines.Clear();
            foreach (var pipeline in await _repo.GetPipelinesLakehouseAsync())
            {
                Pipelines.Add(pipeline);
            }

            TablesLakehouse.Clear();
            foreach (var table in await _repo.GetTablesLakehouseAsync())
            {
                TablesLakehouse.Add(table);
            }

            var bronzeSet = new HashSet<string>(await _repo.GetBronzeTableNamesAsync(), StringComparer.OrdinalIgnoreCase);
            ExcedeTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(_excedeDatabase))
                .Select(n => new ExcedeTablePick(n, bronzeSet.Contains(n)))
                .ToList();

            if (PipelineList.SelectedItem is null && Pipelines.Count > 0)
            {
                PipelineList.SelectedIndex = 0;
            }

            _tablesView.Refresh();
            StatusText.Text = $"Loaded {Pipelines.Count} pipeline(s), {TablesLakehouse.Count} table(s).";
        }
        catch (Exception ex)
        {
            HeaderText.Text = "Load failed: " + ex.Message;
            StatusText.Text = "Load failed: " + ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---- Lakehouse pipelines (master) ----

    private async void RefreshPipelines_Click(object sender, RoutedEventArgs e) => await LoadAllAsync();

    private async void AddPipeline_Click(object sender, RoutedEventArgs e)
    {
        var pipeline = new Pipeline { PipelineName = "New Pipeline", Enabled = true };
        var dialog = new PipelineEditWindow(pipeline) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (Pipelines.Any(p => string.Equals(p.PipelineName, pipeline.PipelineName, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"A pipeline named \"{pipeline.PipelineName}\" already exists — not added.";
            return;
        }

        try
        {
            await _repo.SavePipelineLakehouseAsync(pipeline);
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

        var dialog = new PipelineEditWindow(pipeline) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await _repo.SavePipelineLakehouseAsync(pipeline);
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

        var count = pipeline.PipelineId != 0 ? await _repo.GetTableCountForPipelineLakehouseAsync(pipeline.PipelineName) : 0;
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
                await _repo.DeletePipelineLakehouseAsync(pipeline.PipelineId);
            }

            Pipelines.Remove(pipeline);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Delete pipeline failed: " + ex.Message;
        }
    }

    private async void PipelineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectedPipelineText.Text = SelectedPipeline?.PipelineName ?? "(none)";
        _tablesView.Refresh();
        // Changing pipeline clears the table selection; blank the work area + detail until a table is picked.
        await LoadTableAsync(null);
        ObjectNamesBox.Text = "";
        TableInPipelinesText.Text = "";
        UpdateAddButtonState();
    }

    // ---- Excede dropdown + pipeline-table grid (both drive the work area) ----

    // The dropdown loads a table only when a choice is COMMITTED -- picking from the list (DropDownClosed) or pressing
    // Enter -- NOT on every type-ahead keystroke.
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
        TablesGridLakehouse.SelectedItem = null;
        _syncingSelection = false;

        UpdateAddButtonState();
        ObjectNamesBox.Text = BuildObjectNamesDetail(pick.TableName);
        TableInPipelinesText.Text = BuildInPipelinesText(pick.TableName);
        await LoadTableAsync(pick.TableName);
    }

    private async void RefreshExcede_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var bronzeSet = new HashSet<string>(await _repo.GetBronzeTableNamesAsync(), StringComparer.OrdinalIgnoreCase);
            ExcedeTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(_excedeDatabase))
                .Select(n => new ExcedeTablePick(n, bronzeSet.Contains(n)))
                .ToList();
            StatusText.Text = "Excede table list refreshed.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Excede refresh failed: " + ex.Message;
        }
    }

    // Selecting a pipeline table drives the work area; it also mirrors the selection into the dropdown so the top row
    // always shows the table on screen (no blank/dead state).
    private async void TablesGridLakehouse_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection)
        {
            return;
        }

        var table = TablesGridLakehouse.SelectedItem as PipelineTableLakehouse;
        _syncingSelection = true;
        SetDropdownToTable(table?.BronzeTableName);
        _syncingSelection = false;

        UpdateAddButtonState();
        ObjectNamesBox.Text = table is null ? "" : BuildObjectNamesDetail(table.BronzeTableName, table.NotebookName);
        TableInPipelinesText.Text = table is null ? "" : BuildInPipelinesText(table.BronzeTableName);
        await LoadTableAsync(table?.BronzeTableName);
    }

    // Points the Excede dropdown at a table by name (or clears it). Caller sets _syncingSelection to stop the dropdown's
    // own commit from clearing the grid back.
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

    // Enables "Add to pipeline" only when a dropdown table + a pipeline are selected and that table isn't a member yet;
    // the tooltip always explains the current state (including WHY it's disabled).
    private void UpdateAddButtonState()
    {
        var pick = ExcedeTableCombo.SelectedItem as ExcedeTablePick;
        var pipeline = SelectedPipeline;
        var alreadyMember = pick is not null && pipeline is not null &&
            TablesLakehouse.Any(t => t.PipelineName == pipeline.PipelineName &&
                                     string.Equals(t.BronzeTableName, pick.TableName, StringComparison.OrdinalIgnoreCase));

        AddToPipelineButton.IsEnabled = pick is not null && pipeline is not null && !alreadyMember;
        AddToPipelineButton.ToolTip =
            pick is null ? "Pick an Excede table first."
            : pipeline is null ? "Select a pipeline first."
            : alreadyMember ? $"{pick.TableName} is already in {pipeline.PipelineName}."
            : $"Add {pick.TableName} to {pipeline.PipelineName}'s run list.";
    }

    // "Add to pipeline": puts the table selected in the Excede dropdown into the selected pipeline's run list (a
    // membership row). Defining a table (dropdown + Generate) and adding it to a pipeline are two explicit steps.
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
            TablesGridLakehouse.SelectedItem = row;
            TablesGridLakehouse.ScrollIntoView(row);
            StatusText.Text = $"Added {pick.TableName} to {pipeline.PipelineName} — click Save to persist.";
        }
        UpdateAddButtonState();
    }

    // Adds a table to the pipeline as a control-table row (object names derived by ProcNaming / LakehouseSparkCodeGen),
    // or returns the existing row if it is already a member. Does not persist -- Save writes the rows.
    private PipelineTableLakehouse? AddTableRow(Pipeline pipeline, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return null;
        }

        var existing = TablesLakehouse.FirstOrDefault(t => t.PipelineName == pipeline.PipelineName &&
            string.Equals(t.BronzeTableName, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var seq = TablesLakehouse.Where(t => t.PipelineName == pipeline.PipelineName)
            .Select(t => t.GroupSeq).DefaultIfEmpty(0).Max() + 10;
        var row = new PipelineTableLakehouse
        {
            PipelineName = pipeline.PipelineName,
            PipelineId = pipeline.PipelineId,
            BronzeTableName = name,
            GroupSeq = seq,
            Enabled = true,
            Dms02LoadProc = ProcNaming.LoadProc(name),
            Dms02GetChangesProc = ProcNaming.GetChangesProc(name),
            LakehouseStagingTable = LakehouseSparkCodeGen.StagingTable(name),
            LakehouseBronzeTable = LakehouseSparkCodeGen.BronzeTable(name),
            LakehouseSilverTable = LakehouseSparkCodeGen.SilverTable(name),
            NotebookName = LakehouseSparkCodeGen.NotebookName(name)
        };
        TablesLakehouse.Add(row);
        _tablesView.Refresh();
        return row;
    }

    private async void DeleteTable_Click(object sender, RoutedEventArgs e)
    {
        // Work off the grid selection; if it's empty (the dropdown drives the work area and clears the grid selection),
        // fall back to the table currently loaded for the selected pipeline -- otherwise Remove silently no-ops.
        var table = TablesGridLakehouse.SelectedItem as PipelineTableLakehouse
                    ?? TablesLakehouse.FirstOrDefault(t =>
                           t.PipelineName == SelectedPipeline?.PipelineName
                           && string.Equals(t.BronzeTableName, (ExcedeTableCombo.SelectedItem as ExcedeTablePick)?.TableName, StringComparison.OrdinalIgnoreCase));
        if (table is null)
        {
            return;
        }

        if (MessageBox.Show($"Delete table \"{table.BronzeTableName}\" from this pipeline?",
                "Delete table", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (table.PipelineTableId != 0)
        {
            await _repo.DeleteTableLakehouseAsync(table.PipelineTableId);
        }

        TablesLakehouse.Remove(table);
        UpdateAddButtonState();
    }

    private async void SaveTables_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Saving tables…";
            foreach (var table in TablesLakehouse)
            {
                await _repo.SaveTableLakehouseAsync(table);
            }

            StatusText.Text = $"Saved {TablesLakehouse.Count} table(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save tables failed: " + ex.Message;
        }
    }

    // Lists the objects the lakehouse flow touches for a table, for the "Object names (detail)" expander.
    private static string BuildObjectNamesDetail(string table, string? notebookName = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DMS02 Bronze (SQL):");
        sb.AppendLine("    dbo." + table);
        sb.AppendLine("    " + ProcNaming.LoadProc(table));
        sb.AppendLine("    " + ProcNaming.GetChangesProc(table));
        sb.AppendLine();
        sb.AppendLine("Lakehouse (Spark):");
        sb.AppendLine("    " + LakehouseSparkCodeGen.StagingTable(table));
        sb.AppendLine("    " + LakehouseSparkCodeGen.BronzeTable(table));
        sb.AppendLine("    " + LakehouseSparkCodeGen.SilverTable(table));
        sb.AppendLine("    notebook " + (string.IsNullOrWhiteSpace(notebookName) ? LakehouseSparkCodeGen.NotebookName(table) : notebookName));
        return sb.ToString().TrimEnd();
    }

    // Other pipelines that also include this table (excluding the selected one, which the header already names).
    private string BuildInPipelinesText(string tableName)
    {
        var current = SelectedPipeline?.PipelineName;
        var others = TablesLakehouse
            .Where(t => string.Equals(t.BronzeTableName, tableName, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.PipelineName)
            .Where(n => !string.Equals(n, current, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n)
            .ToList();
        return others.Count == 0 ? "" : "Also in: " + string.Join(", ", others);
    }

    // ---- Table load + column selection (shared with the SQL pipeline via _ExcedeETLColumn) ----

    private async Task LoadTableAsync(string? tableName)
    {
        await AutoSaveColumnChoicesIfDirtyAsync();   // persist the previous table's edits before switching

        _currentTable = string.IsNullOrWhiteSpace(tableName) ? null : tableName.Trim();
        GenerateButton.IsEnabled = false;
        DateFieldCombo.ItemsSource = null;
        _columns = new();
        _columnChoices = new();
        _savedChoiceBaseline = "";
        ColumnsGrid.ItemsSource = null;
        GenerateTargetText.Text = _currentTable is null ? "" : $"→ {_currentTable}";

        if (_currentTable is null)
        {
            return;
        }

        ShowBusy($"Loading {_currentTable}…");
        try
        {
            StatusText.Text = $"Loading {_currentTable}…";
            _columns = await _repo.GetExcedeColumnsAsync(_excedeDatabase, _currentTable);

            // Editable column selections (checkbox + note), shared with the SQL pipeline via _ExcedeETLColumn: live
            // columns + saved Include/Note (default include; binary LOBs auto-exclude) + reference business metadata.
            var tableId = await _repo.GetExcedeTableIdAsync(_currentTable);
            var saved = (await _repo.GetColumnChoicesAsync(tableId))
                .ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
            var catalog = await LoadCatalogColumnsAsync(_currentTable);

            _columnChoices = _columns.Select((c, i) =>
            {
                catalog.TryGetValue(c.Name, out var meta);
                if (saved.TryGetValue(c.Name, out var s))
                {
                    return new ExcedeColumnChoice
                    {
                        ColumnName = c.Name, SqlType = c.SqlType, Ordinal = i, Included = s.Included, ExcludeNote = s.ExcludeNote,
                        BusinessName = meta?.BusinessName, BusinessDescription = meta?.Description
                    };
                }
                var binary = BronzeCodeGen.IsBinaryType(c.SqlType) && !BronzeCodeGen.IsRowVersion(c.Name);
                return new ExcedeColumnChoice
                {
                    ColumnName = c.Name, SqlType = c.SqlType, Ordinal = i,
                    Included = !binary, ExcludeNote = binary ? BinaryExcludeNote : null,
                    BusinessName = meta?.BusinessName, BusinessDescription = meta?.Description
                };
            }).ToList();
            foreach (var choice in _columnChoices)
            {
                choice.PropertyChanged += OnColumnChoiceChanged;
            }
            _savedChoiceBaseline = ChoiceSignature();
            ColumnsGrid.ItemsSource = _columnChoices;

            var dateColumns = _columns
                .Where(c => c.SqlType.IndexOf("date", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(c => c.Name)
                .ToList();
            var options = new List<string> { NoDateOption };
            options.AddRange(dateColumns);
            DateFieldCombo.ItemsSource = options;
            var preferred = dateColumns.FirstOrDefault(c => string.Equals(c, "DateUpdate", StringComparison.OrdinalIgnoreCase));
            DateFieldCombo.SelectedItem = preferred ?? NoDateOption;
            SyncLookbackEnabled();

            GenerateButton.IsEnabled = true;
            StatusText.Text = $"{_currentTable}: {_columns.Count} column(s). Choose a date field / lookback and Generate.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Column load failed: " + ex.Message;
        }
        finally
        {
            HideBusy();
        }
    }

    private void FabricApiTest_Click(object sender, RoutedEventArgs e)
    {
        new FabricApiTestWindow(AppSettings.Current.ConnectionString) { Owner = this }.Show();
    }

    // Busy overlay shown during DB-bound work (table column load, DMS02 apply). The awaits yield the UI thread so it paints.
    private void ShowBusy(string message)
    {
        BusyText.Text = message;
        BusyOverlay.Visibility = Visibility.Visible;
    }

    private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

    private void DateField_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncLookbackEnabled();

    // Lookback is a date window, so it only applies when a date column is chosen.
    private void SyncLookbackEnabled()
    {
        var hasDate = DateFieldCombo.SelectedItem is string s
                      && !string.Equals(s, NoDateOption, StringComparison.Ordinal);
        LookbackCombo.IsEnabled = hasDate;
        if (!hasDate)
        {
            LookbackCombo.SelectedValue = BronzeCodeGen.NoneLookback;
        }
        else if ((LookbackCombo.SelectedValue as string) == BronzeCodeGen.NoneLookback)
        {
            LookbackCombo.SelectedValue = BronzeCodeGen.DefaultLookback;
        }
    }

    private async void SaveColumns_Click(object sender, RoutedEventArgs e) => await SaveColumnSelectionsAsync();

    // Persists the Source columns grid (Include + note) to dbo._ExcedeETLColumn -- shared with the Base View Creator and
    // the SQL pipeline. Creates the _ExcedeETLTable row if needed.
    private async Task SaveColumnSelectionsAsync()
    {
        if (_currentTable is null || _columnChoices.Count == 0)
        {
            return;
        }
        try
        {
            var tableId = await _repo.EnsureExcedeTableIdAsync(_currentTable);
            await _repo.SaveColumnChoicesAsync(tableId, _columnChoices);
            _savedChoiceBaseline = ChoiceSignature();
            var excluded = _columnChoices.Count(c => !c.Included);
            StatusText.Text = $"Saved column selections for {_currentTable} — {_columnChoices.Count - excluded} included, {excluded} excluded.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save column selections failed: " + ex.Message;
        }
    }

    // Saves only if the selections changed since load/last-save -- called before switching tables and before Generate, so
    // edits are never silently lost.
    private async Task AutoSaveColumnChoicesIfDirtyAsync()
    {
        if (_currentTable is null || _columnChoices.Count == 0 || ChoiceSignature() == _savedChoiceBaseline)
        {
            return;
        }
        await SaveColumnSelectionsAsync();
    }

    // Compact fingerprint (name + included + note) to detect unsaved edits.
    private string ChoiceSignature() =>
        string.Join("|", _columnChoices.Select(c => $"{c.ColumnName}:{(c.Included ? 1 : 0)}:{c.ExcludeNote}"));

    // Live status as the grid is edited: included/excluded counts + an unsaved marker.
    private void OnColumnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_columnChoices.Count == 0)
        {
            return;
        }
        var excluded = _columnChoices.Count(c => !c.Included);
        var dirty = ChoiceSignature() != _savedChoiceBaseline;
        StatusText.Text = $"{_currentTable}: {_columnChoices.Count - excluded} included, {excluded} excluded{(dirty ? " — unsaved" : "")}.";
    }

    // ---- Generation ----

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable is null)
        {
            return;
        }

        var table = _currentTable;
        try
        {
            GenerateButton.IsEnabled = false;
            StatusText.Text = $"Generating {table}…";

            var columns = _columns.Count > 0 ? _columns : await _repo.GetExcedeColumnsAsync(_excedeDatabase, table);

            // Overlay the Excede dictionary catalog's flag decode so silver emits a decoded sibling next to each flag.
            var flagCatalog = await LoadCatalogColumnsAsync(table);
            columns = columns
                .Select(c => flagCatalog.TryGetValue(c.Name, out var meta) && !string.IsNullOrWhiteSpace(meta.FlagDecode)
                    ? c with { FlagDecode = meta.FlagDecode }
                    : c)
                .ToList();

            var pk = await _repo.GetExcedePrimaryKeyColumnsAsync(_excedeDatabase, table);

            // Silver surrogate keys: live FKs merged with the curated Schema Studio relationships, filtered to FK
            // columns that exist on this table, named like the Base View Creator (via SilverKeyPlanner).
            var columnNames = new HashSet<string>(columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            var foreignKeys = (await BuildMergedForeignKeysAsync(table))
                .Where(fk => fk.Columns.All(c => columnNames.Contains(c.Local)))
                .ToList();
            var surrogateKeys = SilverKeyPlanner.Build(table, pk, foreignKeys);

            // Exclusions come from the editable Source columns grid (shared with the SQL pipeline via _ExcedeETLColumn).
            // Persist any pending edits first so the generated code matches what's shown. PK columns are always kept.
            await AutoSaveColumnChoicesIfDirtyAsync();
            var pkKeep = new HashSet<string>(pk, StringComparer.OrdinalIgnoreCase);
            var choiceByName = _columnChoices.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);

            var excludedForDisplay = new List<(BronzeColumn Column, string? Note)>();
            foreach (var col in columns)
            {
                if (pkKeep.Contains(col.Name))
                {
                    continue;
                }
                if (choiceByName.TryGetValue(col.Name, out var choice))
                {
                    if (!choice.Included)
                    {
                        excludedForDisplay.Add((col, choice.ExcludeNote));
                    }
                }
                else if (BronzeCodeGen.IsBinaryType(col.SqlType) && !BronzeCodeGen.IsRowVersion(col.Name))
                {
                    excludedForDisplay.Add((col, BinaryExcludeNote));   // safety net for a column not in the grid
                }
            }

            var dateColumn = DateFieldCombo.SelectedItem as string;
            if (string.Equals(dateColumn, NoDateOption, StringComparison.Ordinal))
            {
                dateColumn = null;
            }
            var lookback = LookbackCombo.SelectedValue as string ?? BronzeCodeGen.DefaultLookback;

            // Step 1 -- DMS02 bronze (SQL): table DDL + Load + GetChanges, one sub-tab per artifact (reused unchanged).
            // These run on the DMS02 bronze (VVG_Bronze) connection, so each tab offers an Apply (Copy + Apply).
            Dms02Tabs.Items.Clear();
            foreach (var art in BronzeCodeGen.Build(_bronzeDatabase, table, columns, pk, dateColumn, lookback))
            {
                Dms02Tabs.Items.Add(MakeDms02Tab(art.Title, art.Batches));
            }

            // Step 2 -- lakehouse bronze (Spark): setup, create table, merge staging -> bronze.
            BronzeTabs.Items.Clear();
            BronzeTabs.Items.Add(MakeCodeTab("Parameters (toggle as parameters cell)", LakehouseSparkCodeGen.BuildParameters(table)));
            BronzeTabs.Items.Add(MakeCodeTab("Setup (schemas + window)", LakehouseSparkCodeGen.BuildSetup(table, lookback)));
            BronzeTabs.Items.Add(MakeCodeTab("Create bronze table", LakehouseSparkCodeGen.BuildCreateBronze(table, columns)));
            BronzeTabs.Items.Add(MakeCodeTab("Merge staging → bronze", LakehouseSparkCodeGen.BuildMergeStagingToBronze(table, pk)));

            // Step 3 -- lakehouse silver (Spark): create table, merge bronze -> silver. (medallion ends here)
            SilverTabs.Items.Clear();
            SilverTabs.Items.Add(MakeCodeTab("Create silver table",
                LakehouseSparkCodeGen.BuildCreateSilver(table, columns, excludedForDisplay, surrogateKeys)));
            SilverTabs.Items.Add(MakeCodeTab("Merge bronze → silver",
                LakehouseSparkCodeGen.BuildMergeBronzeToSilver(table, pk, columns, excludedForDisplay, surrogateKeys, dateColumn)));

            // Step 4 -- gold (Fabric Warehouse): explicit staging + gold DDL + the silver -> gold MERGE. The app's Gold tab
            // offers an optional Apply (staging + gold) to the warehouse; the notebook cell self-bootstraps the same DDL,
            // truncates + connector-appends, and runs the MERGE over pyodbc (Entra token) -- so the notebook owns bronze -> gold.
            var goldWarehouse = AppSettings.Current.GoldWarehouseCatalog;
            var goldServer = AppSettings.Current.HasGoldWarehouseConnection
                ? new SqlConnectionStringBuilder(AppSettings.Current.GoldWarehouseConnectionString).DataSource
                : "";
            var stagingDdl = BronzeCodeGen.BuildGoldStagingTableCreateIfAbsent(table, columns, surrogateKeys, excludedForDisplay);
            var goldDdl = BronzeCodeGen.BuildGoldTableCreateIfAbsent(table, columns, pk, surrogateKeys, excludedForDisplay);
            var goldMerge = BronzeCodeGen.BuildGoldMergeStatement(table, columns, pk, surrogateKeys, columns, excludedForDisplay);
            var goldDdlAll = stagingDdl.Concat(goldDdl).ToList();
            GoldTabs.Items.Clear();
            GoldTabs.Items.Add(MakeGoldTab("Staging + gold tables (Warehouse)", goldDdlAll));

            // Full notebook: one copyable textbox per cell (tab-in-tab), in run order -- paste each into its own Fabric
            // notebook cell. No %%configure cell: the lakehouse is bound as the notebook's ATTACHED default (data item),
            // so notebooks can share one Spark session under high-concurrency mode. Attach the lakehouse before running.
            NotebookTabs.Items.Clear();
            NotebookTabs.Items.Add(MakeCodeTab("1 · Parameters (toggle as parameters cell)", LakehouseSparkCodeGen.BuildParameters(table)));
            NotebookTabs.Items.Add(MakeCodeTab("2 · Setup (schemas + window)", LakehouseSparkCodeGen.BuildSetup(table, lookback)));
            NotebookTabs.Items.Add(MakeCodeTab("3 · Create bronze table", LakehouseSparkCodeGen.BuildCreateBronze(table, columns)));
            NotebookTabs.Items.Add(MakeCodeTab("4 · Merge staging → bronze", LakehouseSparkCodeGen.BuildMergeStagingToBronze(table, pk)));
            NotebookTabs.Items.Add(MakeCodeTab("5 · Create silver table",
                LakehouseSparkCodeGen.BuildCreateSilver(table, columns, excludedForDisplay, surrogateKeys)));
            NotebookTabs.Items.Add(MakeCodeTab("6 · Merge bronze → silver",
                LakehouseSparkCodeGen.BuildMergeBronzeToSilver(table, pk, columns, excludedForDisplay, surrogateKeys, dateColumn)));
            NotebookTabs.Items.Add(MakeCodeTab("7 · Gold (Warehouse): staging + gold + merge",
                LakehouseSparkCodeGen.BuildGoldWarehouseCell(table, goldWarehouse, goldServer, goldDdlAll, goldMerge, dateColumn)));
            NotebookTabs.Items.Add(MakeCodeTab("8 · Run receipt (exit)", LakehouseSparkCodeGen.BuildExitReceipt(table)));

            StatusText.Text = $"Generated {table}: notebook {LakehouseSparkCodeGen.NotebookName(table)} · "
                + $"{columns.Count - excludedForDisplay.Count} col(s) to silver · {surrogateKeys.Count} surrogate key(s) · {pk.Count} key column(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Generate failed: " + ex.Message;
            ErrorDialog.ShowError(this, "Generate failed", $"Generating {table} failed.", ex.ToString());
        }
        finally
        {
            GenerateButton.IsEnabled = _currentTable is not null;
        }
    }

    private void CopyTag_Click(object sender, RoutedEventArgs e) => CopyToClipboard((sender as Button)?.Tag as string ?? "");

    // Builds a sub-tab holding one artifact's code: a Copy button over a read-only monospace box. The code is stashed on
    // the button's Tag so a single handler (CopyTag_Click) copies whichever tab's Copy was clicked.
    private TabItem MakeCodeTab(string header, string code)
    {
        var box = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            AcceptsTab = true
        };
        var copy = new Button
        {
            Content = "Copy",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6),
            Padding = new Thickness(12, 2, 12, 2),
            Tag = code
        };
        copy.Click += CopyTag_Click;

        var dock = new DockPanel();
        DockPanel.SetDock(copy, Dock.Top);
        dock.Children.Add(copy);
        dock.Children.Add(box);
        return new TabItem { Header = header, Content = dock };
    }

    // Like MakeCodeTab, but for a DMS02 bronze (SQL) artifact: Copy + Apply over the read-only box. Apply runs the
    // artifact's batches against the DMS02 bronze (VVG_Bronze) connection -- the only step that can be deployed from
    // here (the Spark steps are notebook-only). Batches are executed individually (CREATE OR ALTER PROC must be first
    // in its batch), so the raw batch list is kept on the Apply button rather than the GO-joined display text.
    private TabItem MakeDms02Tab(string header, IReadOnlyList<string> batches)
    {
        var code = string.Join(Environment.NewLine + "GO" + Environment.NewLine, batches);
        var box = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            AcceptsTab = true
        };
        var copy = new Button
        {
            Content = "Copy",
            Margin = new Thickness(6, 6, 0, 6),
            Padding = new Thickness(12, 2, 12, 2),
            Tag = code
        };
        copy.Click += CopyTag_Click;
        var apply = new Button
        {
            Content = $"Apply to {_bronzeDatabase}",
            Margin = new Thickness(8, 6, 6, 6),
            Padding = new Thickness(12, 2, 12, 2),
            ToolTip = $"Run this SQL against the DMS02 bronze database ({_bronzeDatabase}). A table DDL that includes DROP TABLE drops and recreates the object — existing data is lost. Procedures are CREATE OR ALTER (safe)."
        };
        apply.Click += async (_, _) => await ApplyDms02Async(header, batches);

        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(copy);
        bar.Children.Add(apply);

        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(box);
        return new TabItem { Header = header, Content = dock };
    }

    // Deploys one DMS02 bronze artifact to VVG_Bronze (the repo's connection) after an explicit destructive-DDL warning.
    private async Task ApplyDms02Async(string title, IReadOnlyList<string> batches)
    {
        if (MessageBox.Show(
                $"Apply \"{title}\" to the DMS02 bronze database ({_bronzeDatabase})?\n\n" +
                "This runs the generated SQL as-is. A table DDL that includes DROP TABLE drops and recreates the " +
                "object — existing data is lost. Procedures are CREATE OR ALTER (safe).\n\nContinue?",
                "Apply to DMS02 bronze", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        ShowBusy($"Applying {title} to {_bronzeDatabase}…");
        try
        {
            StatusText.Text = $"Applying {title} to {_bronzeDatabase}…";
            await _repo.ExecuteBatchesAsync(batches);
            StatusText.Text = $"Applied {title} to {_bronzeDatabase}.";
            HideBusy();
            MessageBox.Show($"{title} applied to {_bronzeDatabase}.", "Apply to DMS02 bronze",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Apply failed: " + ex.Message;
            ErrorDialog.ShowError(this, "Apply failed", $"Applying {title} to {_bronzeDatabase} failed.", ex.ToString());
        }
        finally
        {
            HideBusy();
        }
    }

    // Like MakeDms02Tab, but the Apply targets the GOLD WAREHOUSE connection (GoldWarehouseConnection) instead of
    // VVG_Bronze. This is the one lakehouse-path artifact that is warehouse T-SQL (the gold table DDL); the Spark steps
    // stay notebook-only. Batches run individually, so the raw batch list is kept on the Apply button.
    private TabItem MakeGoldTab(string header, IReadOnlyList<string> batches)
    {
        var code = string.Join(Environment.NewLine + "GO" + Environment.NewLine, batches);
        var box = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            AcceptsTab = true
        };
        var copy = new Button
        {
            Content = "Copy",
            Margin = new Thickness(6, 6, 0, 6),
            Padding = new Thickness(12, 2, 12, 2),
            Tag = code
        };
        copy.Click += CopyTag_Click;
        var warehouse = AppSettings.Current.GoldWarehouseCatalog;
        var apply = new Button
        {
            Content = $"Apply to {warehouse}",
            Margin = new Thickness(8, 6, 6, 6),
            Padding = new Thickness(12, 2, 12, 2),
            ToolTip = $"Run this DDL against the gold Fabric Warehouse ({warehouse}). Create-if-absent — it does NOT drop an existing table (no data loss)."
        };
        apply.Click += async (_, _) => await ApplyGoldAsync(header, batches);

        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(copy);
        bar.Children.Add(apply);

        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(box);
        return new TabItem { Header = header, Content = dock };
    }

    // Deploys the gold table DDL to the gold Fabric Warehouse (GoldWarehouseConnection). Create-if-absent, so no
    // destructive-DDL warning -- it never drops an existing table. Interactive (AAD) auth may prompt a browser first time.
    private async Task ApplyGoldAsync(string title, IReadOnlyList<string> batches)
    {
        var warehouse = AppSettings.Current.GoldWarehouseCatalog;
        if (!AppSettings.Current.HasGoldWarehouseConnection)
        {
            MessageBox.Show("No gold warehouse connection configured — set GoldWarehouseConnection in Settings.",
                "Apply to gold warehouse", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(
                $"Apply \"{title}\" to the gold Fabric Warehouse ({warehouse})?\n\n" +
                "This creates the gold table only if it does not already exist (no drop, no data loss).\n\nContinue?",
                "Apply to gold warehouse", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        ShowBusy($"Applying {title} to {warehouse}…");
        try
        {
            StatusText.Text = $"Applying {title} to {warehouse}…";
            await new PipelineRepository(AppSettings.Current.GoldWarehouseConnectionString).ExecuteBatchesAsync(batches);
            StatusText.Text = $"Applied {title} to {warehouse}.";
            HideBusy();
            MessageBox.Show($"{title} applied to {warehouse}.", "Apply to gold warehouse",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Apply failed: " + ex.Message;
            ErrorDialog.ShowError(this, "Apply failed", $"Applying {title} to {warehouse} failed.", ex.ToString());
        }
        finally
        {
            HideBusy();
        }
    }

    private void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = "Copied to clipboard.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Copy failed: " + ex.Message;
        }
    }

    // The silver FK surrogate keys come from two sources, merged like BaseViewCreator: the source table's live declared
    // foreign keys plus the curated Schema Studio relationships (which also carry the non-schema "tribal" FKs). A saved
    // relationship matching a live FK is skipped. Replicated from MedallionFlowControl so the keys match exactly.
    private async Task<List<SilverForeignKey>> BuildMergedForeignKeysAsync(string table)
    {
        var merged = new List<SilverForeignKey>(await _repo.GetExcedeForeignKeysAsync(_excedeDatabase, table));
        var seen = new HashSet<string>(merged.Select(Signature), StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_schemaStudioConnectionString))
        {
            try
            {
                var databases = await new DatabaseRepository(_schemaStudioConnectionString).GetAllAsync();
                var databaseId = databases
                    .FirstOrDefault(d => string.Equals(d.DatabaseName, _excedeDatabase, StringComparison.OrdinalIgnoreCase))?.DatabaseId ?? 0;
                if (databaseId != 0)
                {
                    var relationships = await new DatabaseRelationshipRepository(_schemaStudioConnectionString)
                        .GetByTableAsync(databaseId, "dbo", table);
                    foreach (var relationship in relationships)
                    {
                        if (relationship.Columns.Count == 0 ||
                            relationship.DiscoverySource.Contains("Child", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var fk = new SilverForeignKey(
                            relationship.TargetTableName,
                            relationship.Columns
                                .OrderBy(column => column.OrdinalPosition)
                                .Select(column => (column.SourceColumnName, column.TargetColumnName))
                                .ToList());
                        if (seen.Add(Signature(fk)))
                        {
                            merged.Add(fk);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = "Schema Studio relationships skipped: " + ex.Message;
            }
        }

        return merged;

        static string Signature(SilverForeignKey fk) =>
            fk.ReferencedTable + "::" + string.Join(",", fk.Columns.Select(c => c.Local));
    }

    // Reference-only flag-decode metadata from the Excede dictionary catalog; never blocks generation if unreachable.
    private async Task<Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>> LoadCatalogColumnsAsync(string table)
    {
        var map = new Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(_schemaStudioConnectionString))
        {
            return map;
        }
        try
        {
            var catalog = new ExcedeCatalogRepository(_schemaStudioConnectionString);
            if (!await catalog.CatalogExistsAsync())
            {
                return map;
            }
            foreach (var meta in await catalog.GetColumnsAsync(table))
            {
                map[meta.ColumnName] = meta;
            }
        }
        catch
        {
            // Business metadata is reference-only.
        }
        return map;
    }
}
