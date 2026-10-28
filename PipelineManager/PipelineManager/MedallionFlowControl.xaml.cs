using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Data.SqlClient;
using PipelineManager.Configuration;
using PipelineManager.Data;
using PipelineManager.Models;
using PipelineManager.Services;
using SchemaStudio.Data.Repositories;

namespace PipelineManager;

/// <summary>
/// The medallion authoring surface for a single table, reusable across windows. Given a table name and the engine
/// connections, it offers date-field / lookback selection, generates the DMS02 bronze + Fabric SQL DB bronze +
/// silver + gold warehouse objects, shows them as a left-to-right flow strip (one stage per engine) with each stage's
/// SQL on demand, applies each stage to the right connection, and badges every stage with a live existence check.
/// </summary>
public partial class MedallionFlowControl : UserControl
{
    private sealed record TabArtifact(WarehouseArtifact Artifact, string ConnectionString, string Target, string ObjectName);

    /// <summary>One medallion stage in the flow strip. Source has no artifacts; the rest carry the object
    /// names to existence-check against their engine and the connection to reach it.</summary>
    private sealed class StageDef
    {
        public string Key = "";
        public string Label = "";
        public string? Target;                                      // matches TabArtifact.Target; null for the source stage
        public string ConnectionString = "";
        public Func<string, IReadOnlyList<string>>? ObjectNames;    // objects to existence-check for a given table
        public bool IsSource;
        public Border Chip = null!;
        public TextBlock Badge = null!;
    }

    private static readonly Brush ChipIdle = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush ChipSelected = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
    private static readonly Brush ChipBorderBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
    private static readonly Brush BadgeExists = new SolidColorBrush(Color.FromRgb(0x15, 0x7F, 0x3B));
    private static readonly Brush BadgeMissing = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
    private static readonly Brush BadgeMuted = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));

    private PipelineRepository? _repo;
    private string _connectionString = "";
    private string _fabricConnectionString = "";
    private string _goldWarehouseConnectionString = "";
    private string _schemaStudioConnectionString = "";
    private string _excedeDatabase = "";
    private string _bronzeDatabase = "";

    private List<TabArtifact> _artifacts = new();

    // Per-artifact hand-edits from the editable SQL box, so a manual edit survives Write to Repo / Commit / stage switches
    // (keyed by the artifact instance; cleared whenever artifacts are regenerated). Without this, Write/Commit re-serialize
    // the generated SQL and silently discard your edits.
    private readonly Dictionary<TabArtifact, string> _editedSql = new();
    private List<BronzeColumn> _selectedColumns = new();
    private List<ExcedeColumnChoice> _columnChoices = new();   // merged source columns + saved Include/Note, for the source grid
    private string _savedChoiceBaseline = "";                  // signature of the choices as loaded/last-saved, to detect unsaved edits
    private bool _hasSavedChoices;                             // true when _ExcedeETLColumn already has saved rows for the current table
    private int _currentTableId;                                // catalog TableId for the current table, 0 if not in the catalog yet
    private string? _currentTable;
    private int _showTableToken;                                // monotonic; a newer ShowTableAsync supersedes in-flight loads so stale fetches can't commit wrong columns

    // Flow-strip stages (the medallion, left to right). Built in Initialize; badges update from the existence check.
    private readonly List<StageDef> _stages = new();
    private StageDef? _selectedStage;
    private StageDef? _lastRenderedStage;   // the stage whose tabs are currently shown -- lets a re-render keep the open tab
    // Per-stage set of object names found MISSING by the last existence check -- drives the per-tab ✓/✗ marks.
    private readonly Dictionary<string, HashSet<string>> _missingByStage = new(StringComparer.Ordinal);

    private const string NoDateOption = "(none — full table)";
    private const string Dms02Target = "DMS02 bronze";
    private const string FabricTarget = "Fabric SQL DB bronze";
    private const string SilverTarget = "Silver (Fabric SQL DB)";
    private const string GoldTarget = "Gold (Warehouse)";
    private const string BinaryExcludeNote = "Binary LOB — kept in bronze only, not surfaced to silver/gold.";

    public MedallionFlowControl()
    {
        InitializeComponent();
        LookbackCombo.ItemsSource = BronzeCodeGen.LookbackOptions;
        LookbackCombo.SelectedValue = BronzeCodeGen.DefaultLookback;
    }

    /// <summary>Wires the engine connections and builds the (static) flow strip. Call once before ShowTableAsync;
    /// safe to call again when the connections change.</summary>
    public void Initialize(string bronzeConnectionString, string excedeDatabase, string fabricConnectionString,
        string goldWarehouseConnectionString, string schemaStudioConnectionString)
    {
        _connectionString = bronzeConnectionString ?? "";
        _fabricConnectionString = fabricConnectionString ?? "";
        _goldWarehouseConnectionString = goldWarehouseConnectionString ?? "";
        _schemaStudioConnectionString = schemaStudioConnectionString ?? "";
        _excedeDatabase = excedeDatabase ?? "";
        _repo = string.IsNullOrWhiteSpace(_connectionString) ? null : new PipelineRepository(_connectionString);
        _bronzeDatabase = string.IsNullOrWhiteSpace(_connectionString)
            ? ""
            : new SqlConnectionStringBuilder(_connectionString).InitialCatalog;
        BuildStageStrip();
    }

    /// <summary>Loads a table's columns and refreshes the strip + existence badges. Pass null to clear.</summary>
    public async Task ShowTableAsync(string? tableName)
    {
        // Before leaving the current table, persist its column selections if they were edited -- so switching tables
        // (or pipelines) never silently loses unchecked columns / notes.
        await AutoSaveColumnChoicesIfDirtyAsync();

        _currentTable = string.IsNullOrWhiteSpace(tableName) ? null : tableName.Trim();
        var token = ++_showTableToken;   // supersede any in-flight load so its stale fetch can't commit wrong columns
        GenerateButton.IsEnabled = _currentTable is not null && _repo is not null;
        GenerateTargetText.Text = _currentTable is null ? "" : $"→ {_currentTable}";

        // A new table invalidates any previously generated output.
        ResetStages();
        DateFieldCombo.ItemsSource = null;
        _selectedColumns = new();
        _columnChoices = new();
        _currentTableId = 0;
        UpdateSourceBadge();   // nothing loaded -> clear any stale "unsaved" mark

        if (_currentTable is null || _repo is null)
        {
            return;
        }

        var requested = _currentTable;
        BusyText.Text = $"Loading {requested}…";
        BusyOverlay.Visibility = Visibility.Visible;
        // Fetch the table's columns up front so the Date field dropdown can offer its date-typed columns.
        try
        {
            var cols = await _repo.GetExcedeColumnsAsync(_excedeDatabase, requested);
            if (token != _showTableToken) { return; }   // a newer selection superseded this load -- don't commit stale columns
            _selectedColumns = cols;

            // Merge the live source columns with any saved Include/Note choices (default: include everything).
            var tableId = await _repo.GetExcedeTableIdAsync(requested);
            var savedList = await _repo.GetColumnChoicesAsync(tableId);
            if (token != _showTableToken) { return; }
            _currentTableId = tableId;
            _hasSavedChoices = savedList.Count > 0;
            var saved = savedList.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);

            // Reference-only business metadata from the Excede dictionary catalog (VVGBI_Integrations) -- shown in the
            // grid so the user sees each column's business name/description while choosing what flows to silver/gold.
            var catalog = await LoadCatalogColumnsAsync(requested);
            if (token != _showTableToken) { return; }

            _columnChoices = cols.Select((c, i) =>
            {
                catalog.TryGetValue(c.Name, out var meta);

                // A saved choice wins. Otherwise default to included -- except binary LOBs, which auto-exclude with a
                // reason (they stay in bronze; the Warehouse can't hold varbinary(max)). The rowversion (TS) is exempt.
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
                    ColumnName = c.Name,
                    SqlType = c.SqlType,
                    Ordinal = i,
                    Included = !binary,
                    ExcludeNote = binary ? BinaryExcludeNote : null,
                    BusinessName = meta?.BusinessName,
                    BusinessDescription = meta?.Description
                };
            }).ToList();
            foreach (var choice in _columnChoices)
            {
                choice.PropertyChanged += OnColumnChoiceChanged;   // live-update the "unsaved" chip as the user edits
            }
            _savedChoiceBaseline = ChoiceSignature();   // freshly loaded == clean; edits diverge from this
            UpdateSourceBadge();

            var dateColumns = cols
                .Where(c => c.SqlType.IndexOf("date", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(c => c.Name)
                .ToList();

            var options = new List<string> { NoDateOption };
            options.AddRange(dateColumns);
            DateFieldCombo.ItemsSource = options;

            var preferred = dateColumns.FirstOrDefault(c => string.Equals(c, "DateUpdate", StringComparison.OrdinalIgnoreCase));
            DateFieldCombo.SelectedItem = preferred ?? NoDateOption;
            SyncLookbackEnabled();

            if (_selectedStage?.IsSource == true)
            {
                RenderStageContent(_selectedStage);
            }
            await RunExistenceCheckAsync(requested);
        }
        catch (Exception ex)
        {
            if (token != _showTableToken) { return; }   // a superseded load failing late -- ignore its error
            StatusText.Text = "Column load failed: " + ex.Message;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // Lookback is a date window, so it only applies when a date column is chosen. With no date, it is forced to
    // None and disabled (full table). When a date is chosen while it was None, default to a sensible window.
    private void DateField_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncLookbackEnabled();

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

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable is null || _repo is null)
        {
            return;
        }

        var table = _currentTable;
        try
        {
            GenerateButton.IsEnabled = false;
            BusyText.Text = $"Generating objects for {table}…";
            BusyOverlay.Visibility = Visibility.Visible;
            StatusText.Text = $"Introspecting {table}…";

            var columns = _selectedColumns.Count > 0
                ? _selectedColumns
                : await _repo.GetExcedeColumnsAsync(_excedeDatabase, table);

            // Overlay the Excede dictionary catalog's flag decode onto the columns, so silver emits a decoded Y/N /
            // labelled sibling next to each flag column (and gold echoes it). Non-flags / absent catalog -> unchanged.
            var flagCatalog = await LoadCatalogColumnsAsync(table);
            columns = columns
                .Select(c => flagCatalog.TryGetValue(c.Name, out var meta) && !string.IsNullOrWhiteSpace(meta.FlagDecode)
                    ? c with { FlagDecode = meta.FlagDecode }
                    : c)
                .ToList();

            var pk = await _repo.GetExcedePrimaryKeyColumnsAsync(_excedeDatabase, table);

            // Silver surrogate keys: the source's live FKs merged with the curated Schema Studio relationships,
            // filtered to FK columns that actually exist on this table, then named like the Base View Creator.
            var columnNames = new HashSet<string>(columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            var foreignKeys = (await BuildMergedForeignKeysAsync(table))
                .Where(fk => fk.Columns.All(c => columnNames.Contains(c.Local)))
                .ToList();
            var surrogateKeys = SilverKeyPlanner.Build(table, pk, foreignKeys);

            // Silver/gold carry only the INCLUDED columns (bronze keeps the full raw copy). PK columns are always kept
            // so the merge key never loses a column; FK source columns are read from bronze, so excluding them is safe.
            var excludedColumns = new HashSet<string>(
                _columnChoices.Where(c => !c.Included).Select(c => c.ColumnName), StringComparer.OrdinalIgnoreCase);
            var pkKeep = new HashSet<string>(pk, StringComparer.OrdinalIgnoreCase);
            var curatedColumns = columns.Where(c => pkKeep.Contains(c.Name) || !excludedColumns.Contains(c.Name)).ToList();

            // Excluded (unchecked, non-PK) columns + their notes, shown commented-out in the silver/gold table DDL.
            var excludedForDisplay = new List<(BronzeColumn Column, string? Note)>();
            foreach (var choice in _columnChoices.Where(c => !c.Included && !pkKeep.Contains(c.ColumnName)))
            {
                var col = columns.FirstOrDefault(sc => string.Equals(sc.Name, choice.ColumnName, StringComparison.OrdinalIgnoreCase));
                if (col is not null)
                {
                    excludedForDisplay.Add((col, choice.ExcludeNote));
                }
            }

            var dateColumn = DateFieldCombo.SelectedItem as string;
            if (string.Equals(dateColumn, NoDateOption, StringComparison.Ordinal))
            {
                dateColumn = null;
            }
            var lookback = LookbackCombo.SelectedValue as string ?? BronzeCodeGen.DefaultLookback;

            // DMS02 bronze (VVG_Bronze) + Fabric SQL DB (bronze AND silver) + gold warehouse -- each tagged with the
            // connection it applies to. Silver lives in the same Fabric SQL DB as bronze (local merge).
            // Each artifact is tagged with its object name (zipped from the owning stage, same order the codegen emits),
            // so we can later fetch that object's deployed definition and diff it before an Apply overwrites it.
            _artifacts = new List<TabArtifact>();
            _editedSql.Clear();   // fresh generation -> drop any prior hand-edits
            _artifacts.AddRange(ZipStage(Dms02Target, _connectionString,
                BronzeCodeGen.Build(_bronzeDatabase, table, columns, pk, dateColumn, lookback), table));
            _artifacts.AddRange(ZipStage(FabricTarget, _fabricConnectionString,
                BronzeCodeGen.BuildFabric(table, columns, pk), table));
            _artifacts.AddRange(ZipStage(SilverTarget, _fabricConnectionString,
                BronzeCodeGen.BuildSilver(table, curatedColumns, pk, surrogateKeys, dateColumn, lookback, excludedForDisplay, columns), table));
            _artifacts.AddRange(ZipStage(GoldTarget, _goldWarehouseConnectionString,
                BronzeCodeGen.BuildGold(table, curatedColumns, pk, surrogateKeys, excludedForDisplay, columns), table));

            ApplyAllButton.IsEnabled = _artifacts.Count > 0;
            SaveToRepoButton.IsEnabled = _artifacts.Count > 0;
            CommitButton.IsEnabled = _artifacts.Count > 0;

            // Jump to the first generation stage so its SQL is showing, then refresh the existence badges.
            var firstStage = _stages.FirstOrDefault(s => !s.IsSource);
            if (firstStage is not null)
            {
                SelectStage(firstStage);
            }
            await RunExistenceCheckAsync(table);

            StatusText.Text = $"Generated objects for {table} — {columns.Count} source column(s), {curatedColumns.Count} to silver/gold, {pk.Count} key column(s).";
        }
        catch (Exception ex)
        {
            ResetStages();
            StatusText.Text = "Generate failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Generate failed",
                $"Generating objects for {table} failed.", FormatError(ex));
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            GenerateButton.IsEnabled = _currentTable is not null && _repo is not null;
        }
    }

    // Pairs each generated artifact with its object name for the stage (same order the codegen emits), so an artifact
    // knows which deployed object to fetch/diff. Names come from the stage's ObjectNames; any extra artifacts get "".
    private IEnumerable<TabArtifact> ZipStage(string target, string connectionString, IEnumerable<WarehouseArtifact> artifacts, string table)
    {
        var list = artifacts.ToList();
        var stage = _stages.FirstOrDefault(s => s.Target == target);
        var names = stage?.ObjectNames?.Invoke(table) ?? (IReadOnlyList<string>)Array.Empty<string>();
        for (var i = 0; i < list.Count; i++)
        {
            yield return new TabArtifact(list[i], connectionString, target, i < names.Count ? names[i] : "");
        }
    }

    // The silver FK surrogate keys come from two sources, merged like BaseViewCreator: the source table's live declared
    // foreign keys (sys.foreign_keys) plus the curated Schema Studio relationships (which also carry the non-schema
    // "tribal" FKs Excede never declares). A saved relationship matching a live FK is skipped; the rest are added.
    private async Task<List<SilverForeignKey>> BuildMergedForeignKeysAsync(string table)
    {
        var merged = new List<SilverForeignKey>(await _repo!.GetExcedeForeignKeysAsync(_excedeDatabase, table));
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
                    var saved = await new DatabaseRelationshipRepository(_schemaStudioConnectionString)
                        .GetByTableAsync(databaseId, "dbo", table);
                    foreach (var relationship in saved)
                    {
                        // Skip child relationships (another table's FK pointing AT this one). BVC excludes them the same
                        // way, via DiscoverySource containing "Child", so a parent dimension gets no surrogate per child.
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

    // Builds the flow strip once: the Excede source, then the four medallion stages, each a clickable chip carrying
    // a status badge. The object names per stage are what the existence check resolves against each engine.
    private void BuildStageStrip()
    {
        _stages.Clear();
        _stages.Add(new StageDef { Key = "SRC", Label = "Excede source", IsSource = true });
        _stages.Add(new StageDef
        {
            Key = "DMS02", Label = "DMS02 Bronze", Target = Dms02Target, ConnectionString = _connectionString,
            ObjectNames = t => new[] { "dbo." + t, ProcNaming.LoadProc(t), ProcNaming.GetChangesProc(t) }
        });
        _stages.Add(new StageDef
        {
            Key = "SQLDB", Label = "SQL DB Bronze", Target = FabricTarget, ConnectionString = _fabricConnectionString,
            ObjectNames = t => new[] { ProcNaming.FabricStagingTable(t), ProcNaming.FabricBronzeTable(t), ProcNaming.FabricMergeProc(t) }
        });
        _stages.Add(new StageDef
        {
            Key = "SILVER", Label = "Silver", Target = SilverTarget, ConnectionString = _fabricConnectionString,
            // Order MUST match BronzeCodeGen.BuildSilver's artifact order (table, GetChanges, merge) so the per-tab
            // existence marks line up with the right object.
            ObjectNames = t => new[] { ProcNaming.SilverTable(t), ProcNaming.SilverGetChangesProc(t), ProcNaming.SilverMergeProc(t) }
        });
        _stages.Add(new StageDef
        {
            Key = "GOLD", Label = "Gold Warehouse", Target = GoldTarget, ConnectionString = _goldWarehouseConnectionString,
            ObjectNames = t => new[] { ProcNaming.GoldStagingTable(t), ProcNaming.GoldTable(t), ProcNaming.GoldMergeWHProc(t) }
        });

        StageStrip.Children.Clear();
        for (var i = 0; i < _stages.Count; i++)
        {
            if (i > 0)
            {
                StageStrip.Children.Add(new TextBlock
                {
                    Text = "▶",
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BadgeMuted
                });
            }

            var stage = _stages[i];
            var badge = new TextBlock
            {
                Text = stage.IsSource ? "" : "—",
                FontSize = 11,
                Foreground = BadgeMuted,
                Margin = new Thickness(0, 2, 0, 0)
            };
            stage.Badge = badge;

            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = stage.Label, FontWeight = FontWeights.SemiBold });
            content.Children.Add(badge);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5, 10, 5),
                BorderBrush = ChipBorderBrush,
                BorderThickness = new Thickness(1),
                Background = ChipIdle,
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = content
            };
            chip.MouseLeftButtonUp += (_, _) => SelectStage(stage);
            stage.Chip = chip;
            StageStrip.Children.Add(chip);
        }
    }

    private void SelectStage(StageDef stage)
    {
        _selectedStage = stage;
        foreach (var s in _stages)
        {
            s.Chip.Background = ReferenceEquals(s, stage) ? ChipSelected : ChipIdle;
        }
        RenderStageContent(stage);
    }

    // Shows the selected stage's generated SQL as inner tabs (one per artifact), each with its own Apply + Copy.
    private void RenderStageContent(StageDef stage)
    {
        if (stage.IsSource)
        {
            StageContent.Content = _columnChoices.Count == 0
                ? new TextBlock
                {
                    Text = "Select a table to load its columns.",
                    Margin = new Thickness(12),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = BadgeMuted
                }
                : BuildColumnSelectionView();
            return;
        }

        var artifacts = _artifacts.Where(a => a.Target == stage.Target).ToList();
        if (artifacts.Count == 0)
        {
            StageContent.Content = new TextBlock
            {
                Text = "No SQL yet — choose a date field / lookback and click Generate.",
                Margin = new Thickness(12),
                Foreground = BadgeMuted
            };
            return;
        }

        // Object names in the SAME order BronzeCodeGen emitted the artifacts, so names[i] is artifacts[i]'s object.
        var names = (_currentTable is not null && stage.ObjectNames is not null)
            ? stage.ObjectNames(_currentTable)
            : (IReadOnlyList<string>)Array.Empty<string>();
        _missingByStage.TryGetValue(stage.Key, out var missing);

        var tabs = new TabControl { Padding = new Thickness(6) };
        for (var i = 0; i < artifacts.Count; i++)
        {
            tabs.Items.Add(new TabItem
            {
                Header = BuildTabHeader(artifacts[i].Artifact.Title, missing, names, i),
                Content = BuildArtifactView(artifacts[i])
            });
        }
        // Keep the open tab across a re-render of the SAME stage (e.g. after an existence check), so refreshing the ✓/✗
        // marks doesn't bounce you back to the first tab; switching to a different stage starts at the first tab.
        var keepIndex = ReferenceEquals(stage, _lastRenderedStage) && StageContent.Content is TabControl prevTabs
            ? prevTabs.SelectedIndex
            : 0;
        tabs.SelectedIndex = keepIndex >= 0 && keepIndex < tabs.Items.Count ? keepIndex : 0;
        _lastRenderedStage = stage;
        StageContent.Content = tabs;
    }

    // A read-only grid-cell style that wraps long text within the column and shows the full value as a tooltip.
    private static Style WrapWithTooltipStyle(string bindingPath)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        style.Setters.Add(new Setter(TextBlock.ToolTipProperty, new Binding(bindingPath)));
        return style;
    }

    // The "Excede source" stage surface: choose which source columns flow to silver/gold (bronze keeps all). Uncheck a
    // column and note why; Save persists to dbo._ExcedeETLColumn. PK columns are always kept regardless of the choice.
    private UIElement BuildColumnSelectionView()
    {
        var grid = new DataGrid
        {
            ItemsSource = _columnChoices,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
        };
        grid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "Include",
            Binding = new Binding("Included") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = 60
        });
        grid.Columns.Add(new DataGridTextColumn { Header = "Column", Binding = new Binding("ColumnName"), IsReadOnly = true, Width = 170 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Type", Binding = new Binding("SqlType"), IsReadOnly = true, Width = 110 });

        // Reference-only business metadata from the Excede dictionary catalog (read-only; description wraps + tooltips).
        grid.Columns.Add(new DataGridTextColumn { Header = "Business name", Binding = new Binding("BusinessName"), IsReadOnly = true, Width = 180 });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Business description",
            Binding = new Binding("BusinessDescription"),
            IsReadOnly = true,
            Width = 360,
            ElementStyle = WrapWithTooltipStyle("BusinessDescription")
        });

        // The "why not" note is a short reason -- keep it narrow; the grid scrolls horizontally for the wider columns.
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Why not (note)",
            Binding = new Binding("ExcludeNote") { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = 100
        });

        var saveButton = new Button
        {
            Content = "Save column selections",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 3, 12, 3),
            Margin = new Thickness(0, 6, 0, 0)
        };
        saveButton.Click += async (_, _) => await SaveColumnSelectionsAsync();
        DockPanel.SetDock(saveButton, Dock.Bottom);

        var header = new TextBlock
        {
            Text = $"{SelectedTableName()} — columns that flow to silver/gold (bronze keeps all). Uncheck one and note why; PK columns are always kept.",
            Margin = new Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap,
            Foreground = BadgeMuted
        };
        DockPanel.SetDock(header, Dock.Top);

        var panel = new DockPanel { Margin = new Thickness(12) };
        panel.Children.Add(header);
        panel.Children.Add(saveButton);
        panel.Children.Add(grid);
        return panel;
    }

    private async Task SaveColumnSelectionsAsync()
    {
        if (_currentTable is null || _repo is null)
        {
            return;
        }

        try
        {
            _currentTableId = await _repo.EnsureExcedeTableIdAsync(_currentTable);
            await _repo.SaveColumnChoicesAsync(_currentTableId, _columnChoices);
            _savedChoiceBaseline = ChoiceSignature();   // now clean -- don't re-save on navigate unless edited again
            _hasSavedChoices = true;
            UpdateSourceBadge();
            var excluded = _columnChoices.Count(c => !c.Included);
            StatusText.Text = $"Saved column selections for {_currentTable} — {_columnChoices.Count - excluded} included, {excluded} excluded.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save column selections failed: " + ex.Message;
        }
    }

    // A compact fingerprint of the current column selections (name + included + note), used to tell whether the user
    // has edited them since they were loaded or last saved.
    private string ChoiceSignature() =>
        string.Join("|", _columnChoices.Select(c => $"{c.ColumnName}:{(c.Included ? 1 : 0)}:{c.ExcludeNote}"));

    // Persists the current table's selections only if they changed since load/last-save. Called before navigating away
    // and before Apply All, so unchecked columns / notes are never lost without the user explicitly clicking Save.
    private async Task AutoSaveColumnChoicesIfDirtyAsync()
    {
        if (_currentTable is null || _repo is null || _columnChoices.Count == 0)
        {
            return;
        }
        if (ChoiceSignature() == _savedChoiceBaseline)
        {
            return;
        }
        await SaveColumnSelectionsAsync();
    }

    // Live indicator on the "Excede source" chip: a warning badge while the column selections differ from what's saved
    // (so pending include/exclude/note edits are visible at a glance), cleared once saved or when nothing is loaded.
    private void UpdateSourceBadge()
    {
        var source = _stages.FirstOrDefault(s => s.IsSource);
        if (source?.Badge is null)
        {
            return;
        }

        if (_columnChoices.Count == 0)
        {
            SetBadge(source, "", BadgeMuted);
            return;
        }

        // Always show a state so the indicator is visible even before any edit: unsaved edits (orange), saved (green),
        // or never-saved defaults (muted).
        if (ChoiceSignature() != _savedChoiceBaseline)
        {
            SetBadge(source, "⚠ unsaved selections", BadgeMissing);
        }
        else if (_hasSavedChoices)
        {
            SetBadge(source, "✓ selections saved", BadgeExists);
        }
        else
        {
            SetBadge(source, "defaults — not saved", BadgeMuted);
        }
    }

    private void OnColumnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateSourceBadge();

    // Reference business metadata for a table's columns from the Excede dictionary catalog (VVGBI_Integrations, reached
    // by three-part name over the Schema Studio connection). Returns an empty map -- never throws -- when no Schema
    // Studio connection is set or the catalog isn't deployed, so a missing catalog just means blank business columns.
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
            // Business metadata is reference-only -- never block the column load if the catalog is unreachable.
        }

        return map;
    }

    // A tab header = the artifact's title plus a green ✓ (exists) / red ✗ (missing) mark from the last existence check.
    // No mark before a check has run (missing is null for the stage).
    private UIElement BuildTabHeader(string title, HashSet<string>? missing, IReadOnlyList<string> names, int index)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (missing is not null && index < names.Count)
        {
            var exists = !missing.Contains(names[index]);
            panel.Children.Add(new TextBlock
            {
                Text = exists ? "✓ " : "✗ ",
                FontWeight = FontWeights.Bold,
                Foreground = exists ? BadgeExists : BadgeMissing
            });
        }
        panel.Children.Add(new TextBlock { Text = title });
        return panel;
    }

    // Clears generated output and resets every stage badge; called on table change and generate failure.
    private void ResetStages()
    {
        _artifacts = new();
        _editedSql.Clear();
        _missingByStage.Clear();
        ApplyAllButton.IsEnabled = false;
        SaveToRepoButton.IsEnabled = false;
        CommitButton.IsEnabled = false;
        foreach (var stage in _stages.Where(s => !s.IsSource))
        {
            SetBadge(stage, "—", BadgeMuted);
        }
        if (_stages.Count > 0)
        {
            SelectStage(_stages[0]);
        }
    }

    private static void SetBadge(StageDef stage, string text, Brush brush)
    {
        stage.Badge.Text = text;
        stage.Badge.Foreground = brush;
    }

    // Resolves each stage's objects against its engine (OBJECT_ID) and paints the badge: exists / missing / no-connection.
    private async Task RunExistenceCheckAsync(string table)
    {
        foreach (var stage in _stages.Where(s => !s.IsSource))
        {
            if (string.IsNullOrWhiteSpace(stage.ConnectionString))
            {
                SetBadge(stage, "no connection", BadgeMuted);
                continue;
            }

            SetBadge(stage, "checking…", BadgeMuted);
            try
            {
                var names = stage.ObjectNames!(table);
                var missing = await new PipelineRepository(stage.ConnectionString).GetMissingObjectsAsync(names);
                _missingByStage[stage.Key] = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
                SetBadge(stage,
                    missing.Count == 0 ? $"✓ all {names.Count} exist" : $"⚠ {missing.Count}/{names.Count} missing",
                    missing.Count == 0 ? BadgeExists : BadgeMissing);
            }
            catch (Exception ex)
            {
                _missingByStage.Remove(stage.Key);
                SetBadge(stage, "check failed", BadgeMissing);
                StatusText.Text = $"{stage.Label} check failed: {ex.Message}";
            }
        }

        // Re-render the open stage so its inner tabs pick up the fresh ✓/✗ marks.
        if (_selectedStage is not null && !_selectedStage.IsSource)
        {
            RenderStageContent(_selectedStage);
        }
    }

    private UIElement BuildArtifactView(TabArtifact ta)
    {
        // Editable: for the handful of tables the generated pattern doesn't fit, you can hand-edit the SQL before
        // applying. (Edits aren't saved -- switching stage/table or re-generating re-renders the generated version.)
        var box = new TextBox
        {
            // Show the hand-edited text if this artifact has been edited since the last Generate; otherwise the generated SQL.
            Text = _editedSql.TryGetValue(ta, out var editedSql)
                ? editedSql
                : string.Join("\nGO\n\n", ta.Artifact.Batches) + "\nGO\n",
            IsReadOnly = false,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            AcceptsTab = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        // Remember edits per artifact so they survive a stage switch and feed Write to Repo / Commit (see CurrentSql).
        box.TextChanged += (_, _) => _editedSql[ta] = box.Text;

        var compareButton = new Button
        {
            Content = "Compare to DB", Width = 120, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Compare this tab's SQL against the live database object (read-only — makes no changes)."
        };
        compareButton.Click += async (_, _) => await CompareToDbAsync(ta, box.Text);

        var compareGitButton = new Button
        {
            Content = "Compare to Git", Width = 120, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Compare this tab's generated SQL against the version last committed to the git repo (read-only)."
        };
        compareGitButton.Click += async (_, _) => await CompareToGitAsync(ta, box.Text);

        var historyButton = new Button
        {
            Content = "History", Width = 90, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Open the repo History focused on THIS object — its commit history, working changes, and git-vs-DB diff."
        };
        historyButton.Click += (_, _) => OpenObjectHistory(ta);

        var applyButton = new Button
        {
            Content = "Apply this tab", Width = 130, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Deploy ONLY this object's DDL to its database — a table is DROPped and recreated (existing data is lost)."
        };
        applyButton.Click += async (_, _) => await ApplyArtifactAsync(ta, box.Text);

        var copyButton = new Button { Content = "Copy", Width = 80, ToolTip = "Copy this SQL to the clipboard." };
        copyButton.Click += (_, _) => CopySql(box.Text);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0)
        };
        buttons.Children.Add(compareButton);
        buttons.Children.Add(compareGitButton);
        buttons.Children.Add(historyButton);
        buttons.Children.Add(applyButton);
        buttons.Children.Add(copyButton);
        DockPanel.SetDock(buttons, Dock.Bottom);

        var panel = new DockPanel { Margin = new Thickness(6) };
        panel.Children.Add(buttons);
        panel.Children.Add(box);
        return panel;
    }

    // Compares THIS tab's SQL (generated, possibly hand-edited) against the live database object -- read-only, no apply.
    // A module (proc/view/fn) comes back verbatim from OBJECT_DEFINITION and is compared as full text; a table keeps no
    // DDL or comments in the database, only columns, so it's compared COLUMNS ONLY. (Git-vs-DB is in History ▸ Deployed.)
    private async Task CompareToDbAsync(TabArtifact ta, string proposed)
    {
        if (string.IsNullOrWhiteSpace(ta.ConnectionString))
        {
            MessageBox.Show($"No {ta.Target} connection is configured — set it in Settings.",
                "Compare to DB", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true, $"Reading {ta.ObjectName} from {ta.Target}…");
        StatusText.Text = $"Reading {ta.ObjectName} from {ta.Target}…";
        try
        {
            var repo = new PipelineRepository(ta.ConnectionString);
            var module = await repo.GetModuleDefinitionAsync(ta.ObjectName);
            string title, deployed, generated;
            if (!string.IsNullOrWhiteSpace(module))
            {
                // Module: the database stores the exact CREATE text -> compare it to the generated SQL in full.
                title = $"{ta.Artifact.Title} — {ta.ObjectName} in {ta.Target}";
                deployed = module;
                generated = proposed;
            }
            else
            {
                // Table: the database keeps no DDL/comments, only columns -> compare COLUMNS only on both sides.
                var live = await repo.GetDeployedTableColumnsAsync(ta.ObjectName);
                title = $"{ta.Artifact.Title} — {ta.ObjectName} in {ta.Target}  (columns only — the database stores no DDL or comments)";
                deployed = live.Count == 0 ? "-- (table not found in the database)" : SchemaCompare.DeployedColumnLines(live);
                generated = SchemaCompare.ColumnLinesOnly(proposed);
            }
            SetBusy(false);
            StatusText.Text = "";
            DiffDialog.ShowCompare(Window.GetWindow(this), title, deployed, generated);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Compare to DB failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Compare to DB failed",
                $"Reading {ta.ObjectName} from {ta.Target} failed.", FormatError(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    // Shows/hides the busy overlay over the whole control; pass a message when showing.
    private void SetBusy(bool busy, string? message = null)
    {
        if (busy && message is not null)
        {
            BusyText.Text = message;
        }
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    // Compares THIS tab's generated SQL against the version last committed to the git repo -- read-only. Git stores the
    // exact text (comments and all), so this is a full-text diff (unlike Compare to DB, which can only honestly show columns).
    private async Task CompareToGitAsync(TabArtifact ta, string proposed)
    {
        var repo = AppSettings.Current.SqlRepoFolder;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
        {
            MessageBox.Show($"The SQL repo folder is not set or does not exist:\n{repo}\n\nSet it in Settings.",
                "Compare to Git", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var table = _currentTable;
        if (table is null)
        {
            return;
        }

        var relPath = $"sql/{ProcNaming.SanitizeToken(table)}/{LayerFolder(ta.Target)}/{RepoFileName(ta)}";
        SetBusy(true, $"Reading {relPath} from git…");
        StatusText.Text = $"Reading {relPath} from git…";
        try
        {
            var committed = await new GitService().ShowAsync(repo, $"HEAD:{relPath}");
            SetBusy(false);
            StatusText.Text = "";
            if (string.IsNullOrEmpty(committed))
            {
                MessageBox.Show($"{relPath} has not been committed to the repo yet.\n\nWrite to Repo and Commit first, then compare.",
                    "Compare to Git", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DiffDialog.ShowCompare(Window.GetWindow(this),
                $"{ta.Artifact.Title} — {relPath}  (committed git  vs  generated)", committed, proposed);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Compare to Git failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Compare to Git failed",
                $"Reading {relPath} from git failed.", FormatError(ex));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CopySql(string sql)
    {
        try
        {
            Clipboard.SetText(sql);
            StatusText.Text = "Copied SQL to clipboard.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Copy failed: " + ex.Message;
        }
    }

    // Applies one stage artifact using the CURRENT (possibly hand-edited) SQL from its box, split into batches on GO.
    private async Task ApplyArtifactAsync(TabArtifact ta, string sql)
    {
        if (string.IsNullOrWhiteSpace(ta.ConnectionString))
        {
            MessageBox.Show($"No {ta.Target} connection is configured — set it in Settings.",
                "Apply", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var target = SelectedTableName();

        if (MessageBox.Show(
                $"Apply {ta.Artifact.Title} ({ta.ObjectName}) to {ta.Target} for {target}?\n\n" +
                "This runs the generated DDL as-is. For a table that includes DROP TABLE — the existing object and its data are dropped and recreated.\n\n" +
                "Continue?",
                "Apply this tab", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        StatusText.Text = $"Applying {ta.Artifact.Title}…";
        try
        {
            await new PipelineRepository(ta.ConnectionString).ExecuteBatchesAsync(SplitBatches(sql));
            StatusText.Text = $"Applied {ta.Artifact.Title}.";
            if (_currentTable is not null)
            {
                await RunExistenceCheckAsync(_currentTable);
            }
            MessageBox.Show($"{target}: {ta.Artifact.Title} applied to {ta.Target}.", "Apply",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Apply failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Apply failed",
                $"{ta.Artifact.Title} -> {ta.Target} failed for {target}.", FormatError(ex));
        }
    }

    // Splits editable SQL into executable batches on lines that are just GO (the batch separator).
    private static IReadOnlyList<string> SplitBatches(string sql) =>
        Regex.Split(sql ?? "", @"(?im)^[\t ]*GO[\t ]*$")
            .Select(b => b.Trim())
            .Where(b => b.Length > 0)
            .ToList();

    private async void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_artifacts.Count == 0)
        {
            return;
        }

        var target = SelectedTableName();
        if (MessageBox.Show(
                $"Apply ALL generated objects for {target}?\n\n" +
                $"Targets: {Dms02Target} + {FabricTarget} + {SilverTarget} + {GoldTarget}.\n\n" +
                "This runs each object's DDL as-is. Tables are DROPped and recreated — existing data in them is lost.\n\n" +
                "Continue?",
                "Apply All", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        // Applying the whole set is a commit point -- persist the column selections so they can't be lost.
        await SaveColumnSelectionsAsync();

        var applied = 0;
        var skipped = 0;
        var failures = new List<string>();
        foreach (var ta in _artifacts)
        {
            if (string.IsNullOrWhiteSpace(ta.ConnectionString))
            {
                skipped++;
                continue;
            }

            StatusText.Text = $"Applying {ta.Artifact.Title}…";
            try
            {
                await new PipelineRepository(ta.ConnectionString).ExecuteBatchesAsync(ta.Artifact.Batches);
                applied++;
            }
            catch (Exception ex)
            {
                // Keep going -- one failing object must not stop the rest.
                failures.Add($"=== {ta.Artifact.Title}  ({ta.Target}) ==={Environment.NewLine}{FormatError(ex)}");
            }
        }

        if (_currentTable is not null)
        {
            await RunExistenceCheckAsync(_currentTable);
        }

        var skipNote = skipped > 0 ? $" ({skipped} skipped — no connection)" : "";
        if (failures.Count == 0)
        {
            StatusText.Text = $"Applied {applied} object(s){skipNote}.";
            MessageBox.Show($"{target}: applied {applied} object(s){skipNote}.", "Apply All",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            StatusText.Text = $"Applied {applied}, failed {failures.Count}{skipNote}.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Apply All - failures",
                $"{target}: applied {applied} object(s), {failures.Count} failed{skipNote}.",
                string.Join(Environment.NewLine + Environment.NewLine, failures));
        }
    }

    // --- Save to Repo (git) --------------------------------------------------
    // The layer folder under sql/<table>/ for a stage. The LAYER names the folder (not just the database) because
    // silver and bronze share the Fabric SQL DB, and both SQL DB bronze and Warehouse gold have a staging.<t> --
    // so the same object name would otherwise collide. Matches the layout documented in the repo README.
    private static string LayerFolder(string target) => target switch
    {
        Dms02Target => "VVG_Bronze",
        FabricTarget => "SQLDB_Bronze",
        SilverTarget => "SQLDB_Silver",
        GoldTarget => "Warehouse_Gold",
        _ => "Other"
    };

    // The repo file name for an artifact: its schema-qualified object name (DMS02's 3-part names drop the leading
    // "VVG_Bronze." so every file is <schema>.<object>), sanitized for the filesystem, with a .sql extension.
    private static string RepoFileName(TabArtifact ta)
    {
        var obj = string.IsNullOrWhiteSpace(ta.ObjectName) ? ta.Artifact.Title : ta.ObjectName;
        const string dbPart = "VVG_Bronze.";
        if (obj.StartsWith(dbPart, StringComparison.OrdinalIgnoreCase))
        {
            obj = obj[dbPart.Length..];
        }
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            obj = obj.Replace(c, '_');
        }
        return obj + ".sql";
    }

    // Reconstructs an artifact's SQL from its GO-separated batches (same text Apply runs), so the committed file
    // matches what deploys. Uses the platform newline to stay consistent with the generator's line endings.
    private static string ArtifactSql(TabArtifact ta)
    {
        var nl = Environment.NewLine;
        return string.Join($"{nl}GO{nl}{nl}", ta.Artifact.Batches) + $"{nl}GO{nl}";
    }

    // The SQL to persist for an artifact: the hand-edited text if its box was edited since the last Generate, otherwise the
    // generated SQL. This is what lets a manual edit flow into Write to Repo / Commit instead of being overwritten.
    private string CurrentSql(TabArtifact ta) => _editedSql.TryGetValue(ta, out var edited) ? edited : ArtifactSql(ta);

    // A JSON snapshot of the inputs that produced this table's SQL: the per-column Include / exclude-note choices plus
    // the date field and lookback. Stable (no timestamps) so re-saving unchanged inputs is a no-op diff.
    private string BuildGenerationJson(string table)
    {
        var dateField = DateFieldCombo.SelectedItem as string;
        if (string.Equals(dateField, NoDateOption, StringComparison.Ordinal))
        {
            dateField = null;
        }

        var snapshot = new
        {
            table,
            dateField,
            lookback = LookbackCombo.SelectedValue as string,
            columns = _columnChoices
                .OrderBy(c => c.Ordinal)
                .Select(c => new { c.ColumnName, c.Included, note = c.ExcludeNote })
                .ToList()
        };
        return JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
    }

    // Writes every generated artifact for the current table to sql/<table>/<layer>/<schema>.<object>.sql in the
    // configured git repo and commits the set (one commit per table). Overwrites on each save; no merge yet.
    // Validates the SQL repo folder exists and is a git repo; warns and returns Ok=false otherwise.
    private async Task<(bool Ok, string Repo, GitService Git)> ValidateRepoAsync(string action)
    {
        var repo = AppSettings.Current.SqlRepoFolder;
        var git = new GitService();
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
        {
            MessageBox.Show($"The SQL repo folder is not set or does not exist:\n{repo}\n\nSet it in Settings.",
                action, MessageBoxButton.OK, MessageBoxImage.Warning);
            return (false, repo, git);
        }
        if (!await git.IsRepositoryAsync(repo))
        {
            MessageBox.Show($"{repo} is not a git repository.", action, MessageBoxButton.OK, MessageBoxImage.Warning);
            return (false, repo, git);
        }
        return (true, repo, git);
    }

    // Writes the current table's generated artifacts + generation.json to sql/<table>/ in the repo -- NO commit. Returns
    // the repo-relative table folder ("sql/<table>"), so the caller can stage/commit exactly that.
    private async Task<string> WriteTableToRepoAsync(string repo, string table)
    {
        var tableFolder = ProcNaming.SanitizeToken(table);
        foreach (var ta in _artifacts)
        {
            var dir = Path.Combine(repo, "sql", tableFolder, LayerFolder(ta.Target));
            Directory.CreateDirectory(dir);
            var sql = CurrentSql(ta);
            await File.WriteAllTextAsync(Path.Combine(dir, RepoFileName(ta)), sql);

            // For a table object (not a proc), snapshot its resolved physical columns beside the .sql: an ordered,
            // structured record that lines up 1:1 with the deployed table and diffs cleanly when a column changes.
            var isTable = sql.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase)
                       && !sql.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase);
            if (isTable)
            {
                var columns = SchemaCompare.ParseTableColumns(sql);
                if (columns.Count > 0)
                {
                    var jsonName = Path.GetFileNameWithoutExtension(RepoFileName(ta)) + ".columns.json";
                    await File.WriteAllTextAsync(Path.Combine(dir, jsonName),
                        JsonSerializer.Serialize(columns, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
        }

        // Snapshot the generation inputs (column choices + date/lookback) next to the SQL, so the repo can reproduce this
        // output and a choice change shows as a small JSON diff beside the SQL diff.
        await File.WriteAllTextAsync(
            Path.Combine(repo, "sql", tableFolder, $"{tableFolder}.generation.json"), BuildGenerationJson(table));
        return $"sql/{tableFolder}";
    }

    // Write to Repo: writes the files only (no commit), so you can review the working diff before committing.
    private async void SaveToRepo_Click(object sender, RoutedEventArgs e)
    {
        if (_artifacts.Count == 0)
        {
            StatusText.Text = "Nothing to write — Generate first.";
            return;
        }

        var table = _currentTable;
        if (table is null)
        {
            return;
        }

        var (ok, repo, _) = await ValidateRepoAsync("Write to Repo");
        if (!ok)
        {
            return;
        }

        try
        {
            SaveToRepoButton.IsEnabled = false;
            StatusText.Text = $"Writing {table} SQL to repo…";
            await WriteTableToRepoAsync(repo, table);
            StatusText.Text = $"Wrote {_artifacts.Count} object(s) for {table} (uncommitted). Review in History ▸ Working changes, then Commit.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Write to Repo failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Write to Repo failed",
                $"Writing {table} SQL to the repo failed.", FormatError(ex));
        }
        finally
        {
            SaveToRepoButton.IsEnabled = _artifacts.Count > 0;
        }
    }

    // Commit: (re)writes the current generation to be safe, then stages sql/<table> and commits -- one commit per table.
    private async void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (_artifacts.Count == 0)
        {
            StatusText.Text = "Nothing to commit — Generate (and Write to Repo) first.";
            return;
        }

        var table = _currentTable;
        if (table is null)
        {
            return;
        }

        var (ok, repo, git) = await ValidateRepoAsync("Commit");
        if (!ok)
        {
            return;
        }

        try
        {
            CommitButton.IsEnabled = false;
            StatusText.Text = $"Committing {table}…";

            var rel = await WriteTableToRepoAsync(repo, table);   // ensure the committed files match the current generation
            var stage = await git.StageAsync(repo, rel);
            if (!stage.Ok)
            {
                StatusText.Text = "Commit: git add failed.";
                ErrorDialog.ShowError(Window.GetWindow(this)!, "Commit", "git add failed.", stage.StdErr);
                return;
            }

            var commit = await git.CommitAsync(repo, $"Save {table} SQL ({_artifacts.Count} objects)", stageAll: false);
            if (commit.Ok)
            {
                StatusText.Text = $"Committed {_artifacts.Count} object(s) for {table}.";
            }
            else if ((commit.StdOut + commit.StdErr).Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = $"{table}: no changes to commit (already up to date).";
            }
            else
            {
                StatusText.Text = "Commit failed.";
                ErrorDialog.ShowError(Window.GetWindow(this)!, "Commit", "git commit failed.",
                    string.IsNullOrWhiteSpace(commit.StdErr) ? commit.StdOut : commit.StdErr);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Commit failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Commit failed", $"Committing {table} failed.", FormatError(ex));
        }
        finally
        {
            CommitButton.IsEnabled = _artifacts.Count > 0;
        }
    }

    // Pushes committed changes to GitHub (origin/main). Auth is whatever git's credential helper holds (gh login).
    private async void Push_Click(object sender, RoutedEventArgs e)
    {
        var repo = AppSettings.Current.SqlRepoFolder;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
        {
            MessageBox.Show($"The SQL repo folder is not set or does not exist:\n{repo}\n\nSet it in Settings.",
                "Sync", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var git = new GitService();
        if (!await git.IsRepositoryAsync(repo))
        {
            MessageBox.Show($"{repo} is not a git repository.", "Sync", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            PushButton.IsEnabled = false;
            StatusText.Text = "Pushing to GitHub…";
            var push = await git.PushAsync(repo);
            if (push.Ok)
            {
                StatusText.Text = "Pushed to origin.";
            }
            else
            {
                StatusText.Text = "Push failed.";
                ErrorDialog.ShowError(Window.GetWindow(this)!, "Sync (push) failed", "git push failed.",
                    string.IsNullOrWhiteSpace(push.StdErr) ? push.StdOut : push.StdErr);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Push failed.";
            ErrorDialog.ShowError(Window.GetWindow(this)!, "Sync failed", "Pushing to GitHub failed.", FormatError(ex));
        }
        finally
        {
            PushButton.IsEnabled = true;
        }
    }

    // Opens the repo's commit history (commits → files → diff) in-app, so changes can be reviewed without leaving the app.
    private void History_Click(object sender, RoutedEventArgs e)
    {
        var repo = AppSettings.Current.SqlRepoFolder;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
        {
            MessageBox.Show($"The SQL repo folder is not set or does not exist:\n{repo}\n\nSet it in Settings.",
                "History", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        new GitHistoryWindow(repo) { Owner = Window.GetWindow(this) }.Show();
    }

    // Opens the repo History focused on ONE object's file (sql/<table>/<layer>/<file>), so you land straight on its diffs.
    private void OpenObjectHistory(TabArtifact ta)
    {
        var repo = AppSettings.Current.SqlRepoFolder;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
        {
            MessageBox.Show($"The SQL repo folder is not set or does not exist:\n{repo}\n\nSet it in Settings.",
                "History", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var table = _currentTable;
        var focusPath = table is null
            ? null
            : $"sql/{ProcNaming.SanitizeToken(table)}/{LayerFolder(ta.Target)}/{RepoFileName(ta)}";
        new GitHistoryWindow(repo, focusPath) { Owner = Window.GetWindow(this) }.Show();
    }

    // Flattens an exception plus its inner-exception chain into readable text. SQL and Entra auth errors nest the
    // real message in InnerException, which ex.Message alone would hide.
    private static string FormatError(Exception ex)
    {
        var chain = new List<string> { $"{ex.GetType().Name}: {ex.Message}" };
        var inner = ex.InnerException;
        while (inner is not null)
        {
            chain.Add($"{inner.GetType().Name}: {inner.Message}");
            inner = inner.InnerException;
        }
        return string.Join(Environment.NewLine, chain);
    }

    private string SelectedTableName() => _currentTable ?? "the selected table";
}
