using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;
using SchemaStudio.Data.Repositories;

namespace PipelineManagerV2;

/// <summary>
/// Reusable editable column-selection editor — loads a table's columns (saved choices + Excede dictionary metadata +
/// binary/sensitive/name-rule defaults), lets the user toggle include + edit the note, and saves to dbo._ExcedeETLColumn.
/// This is the SAME load/default/save logic as the classic window, lifted into one control so the tree shell and the
/// classic window can't drift apart. Hosted by <see cref="StudioShellWindow"/>; the classic window can adopt it later.
/// </summary>
public partial class ColumnEditorControl : UserControl, IDirtyEditor
{
    private const string BinaryExcludeNote = "Binary LOB — kept in bronze only, not surfaced to silver.";
    private const string SensitiveExcludeNote = "Sensitive (Excede dictionary) — excluded from silver/gold.";

    private PipelineRepository? _repo;
    private string _excedeDatabase = "";
    private string _schemaStudio = "";
    private string? _table;
    private List<ExcedeColumnChoice> _choices = new();

    public ColumnEditorControl() => InitializeComponent();

    /// <summary>Supply the connections before <see cref="LoadAsync"/>.</summary>
    public void Configure(PipelineRepository repo, string excedeDatabase, string schemaStudioConnectionString)
    {
        _repo = repo;
        _excedeDatabase = excedeDatabase;
        _schemaStudio = schemaStudioConnectionString;
    }

    // Always false: column edits are kept in the SESSION (SessionEdits) as you make them, so navigating away never loses
    // them and never triggers a "save to the DB?" prompt. The DB write happens only when you Publish on the Deploy node.
    public bool IsDirty => false;

    /// <summary>Loads (or reloads) the column selections for a table.</summary>
    public async Task LoadAsync(string table)
    {
        if (_repo is null)
        {
            return;
        }
        _table = table;
        HeaderText.Text = $"{table}  ▸  Columns";
        BusyText.Text = $"Loading {table}…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var columns = await _repo.GetExcedeColumnsAsync(_excedeDatabase, table);
            var tableId = await _repo.GetExcedeTableIdAsync(table);
            // Prefer this session's PENDING (unsaved) choices so re-entering the node shows them; else the saved DB set.
            var saved = (SessionEdits.GetColumns(table) ?? await _repo.GetColumnChoicesAsync(tableId))
                .ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
            var catalog = await LoadCatalogAsync(table);

            _choices = columns.Select((c, i) =>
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
                var binary = BronzeGen.IsBinaryType(c.SqlType) && !BronzeGen.IsRowVersion(c.Name);
                var sensitive = !binary && meta?.IsSensitive == true;
                var filterNote = (binary || sensitive) ? null : ColumnFilterRules.Match(c.Name);
                return new ExcedeColumnChoice
                {
                    ColumnName = c.Name, SqlType = c.SqlType, Ordinal = i,
                    Included = !binary && !sensitive && filterNote is null,
                    ExcludeNote = binary ? BinaryExcludeNote : sensitive ? SensitiveExcludeNote : filterNote,
                    BusinessName = meta?.BusinessName, BusinessDescription = meta?.Description
                };
            }).ToList();

            foreach (var choice in _choices)
            {
                choice.PropertyChanged += OnChoiceChanged;
            }
            Grid.ItemsSource = _choices;
            UpdateStatus();
        }
        catch (Exception ex)
        {
            HeaderText.Text = $"{table}  ▸  Columns — load failed: {ex.Message}";
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Persists the current selections to dbo._ExcedeETLColumn (creating the catalog row if needed).</summary>
    public async Task<bool> SaveAsync()
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);   // flush any in-progress cell edit into the bound choices first
        if (_repo is null || _table is null || _choices.Count == 0)
        {
            return false;
        }
        try
        {
            var tableId = await _repo.EnsureExcedeTableIdAsync(_table);
            await _repo.SaveColumnChoicesAsync(tableId, _choices);
            UpdateStatus(saved: true);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed: " + ex.Message;
            return false;
        }
    }

    private void OnChoiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Keep edits in the session (never lost on navigation, never written to the DB until Publish). Generate on the
        // Deploy / CI-CD node reads these; Publish flushes them to the DB.
        if (_table is not null)
        {
            SessionEdits.SetColumns(_table, _choices);
        }
        UpdateStatus();
    }

    private async Task<Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>> LoadCatalogAsync(string table)
    {
        var map = new Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(_schemaStudio))
        {
            return map;
        }
        try
        {
            var catalog = new ExcedeCatalogRepository(_schemaStudio);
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
            // Business metadata is reference-only; absence never blocks editing.
        }
        return map;
    }

    private void UpdateStatus(bool saved = false)
    {
        var excluded = _choices.Count(c => !c.Included);
        var included = _choices.Count - excluded;
        if (saved)
        {
            StatusText.Text = $"Saved — {included} included, {excluded} excluded.";
            return;
        }
        var pending = _table is not null && SessionEdits.HasColumns(_table);
        StatusText.Text = $"{included} included, {excluded} excluded"
                          + (pending ? " — pending (saved to the DB when you Publish on Deploy / CI-CD)" : "") + ".";
    }
}
