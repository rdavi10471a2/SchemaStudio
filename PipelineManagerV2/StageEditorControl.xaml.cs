using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Per-stage run-config editor: the dev/test/prod rows of dbo._ExcedeETLTableStage for one table (Enabled / AllTime /
/// FromDate). SESSION model: edits are kept in-app (SessionEdits) as you make them — navigating away NEVER writes to the DB —
/// and are flushed to the DB by the "Save stages" button (pipeline runs read the saved rows). Hosted by the tree shell for a
/// table's Load config node.
/// </summary>
public partial class StageEditorControl : UserControl, IDirtyEditor
{
    private PipelineRepository? _repo;
    private string? _table;
    private List<ExcedeTableStage> _stages = new();

    public StageEditorControl() => InitializeComponent();

    public void Configure(PipelineRepository repo) => _repo = repo;

    // Always false: edits are kept in the SESSION as you make them, so navigating away never prompts and never writes to the
    // DB. "Save stages" is the explicit flush (runs read the saved rows).
    public bool IsDirty => false;

    public async Task LoadAsync(string table)
    {
        if (_repo is null)
        {
            return;
        }
        _table = table;
        HeaderText.Text = $"{table}  ▸  Load config (per stage)";
        BusyText.Text = $"Loading {table}…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var tableId = await _repo.GetExcedeTableIdAsync(table);
            // Prefer this session's PENDING (unsaved) rows so re-entering the node shows them; else the saved DB rows.
            _stages = SessionEdits.GetStages(table) ?? await _repo.GetTableStagesAsync(tableId);
            foreach (var s in _stages)
            {
                s.PropertyChanged += OnChanged;
            }
            Grid.ItemsSource = _stages;
            UpdateStatus();
        }
        catch (Exception ex)
        {
            HeaderText.Text = $"{table}  ▸  Load config — load failed: {ex.Message}";
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    public async Task<bool> SaveAsync()
    {
        if (_repo is null || _table is null || _stages.Count == 0)
        {
            return false;
        }
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        try
        {
            var tableId = await _repo.EnsureExcedeTableIdAsync(_table);
            await _repo.SaveTableStagesAsync(tableId, _stages);
            SessionEdits.ClearStages(_table);
            StatusText.Text = "Saved to the database — pipeline runs will use these.";
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed: " + ex.Message;
            return false;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Keep edits in the session (never lost on navigation, never written to the DB until Save stages).
        if (_table is not null)
        {
            SessionEdits.SetStages(_table, _stages);
        }
        UpdateStatus();
    }

    private void UpdateStatus() =>
        StatusText.Text = _table is not null && SessionEdits.HasStages(_table)
            ? "Pending — click Save stages to write them for pipeline runs."
            : "Saved.";
}
