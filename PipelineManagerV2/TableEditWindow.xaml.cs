using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;

namespace PipelineManagerV2;

/// <summary>
/// Modal to edit one pipeline-table row: membership (GroupSeq/Enabled), the window (AllTime/FromDate), the catalog
/// config (parent-date relationship + lakehouse clustering, persisted to dbo._ExcedeETLTable), and the manual-edit note.
/// Columns + config load async on open. Row membership/note fields are edited in place; the catalog config is exposed
/// via <see cref="ParentConfig"/>. The caller persists both when DialogResult is true.
/// </summary>
public partial class TableEditWindow : Window
{
    private readonly PipelineTableLakehouse _row;
    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private bool _loading;
    private List<string> _ownDateColumns = new();
    private List<string> _parentDateColumns = new();
    private List<ExcedeTableStage> _stages = new();

    /// <summary>The catalog config (parent-date + clustering) as edited; valid after a Save (DialogResult == true).</summary>
    public ExcedeTableParentConfig ParentConfig { get; private set; } = new();

    /// <summary>The per-stage run config (dev/test/prod Enabled/AllTime/FromDate) as edited; valid after a Save.</summary>
    public IReadOnlyList<ExcedeTableStage> StageRows => _stages;

    public TableEditWindow(PipelineTableLakehouse row, PipelineRepository repo, string excedeDatabase)
    {
        _row = row;
        _repo = repo;
        _excedeDatabase = excedeDatabase;
        InitializeComponent();

        Title = $"Edit table — {row.BronzeTableName}";
        HeaderText.Text = row.BronzeTableName;
        GroupSeqText.Text = row.GroupSeq.ToString();
        ManuallyEditedCheck.IsChecked = row.ManuallyEdited;
        ManualEditNoteText.Text = row.ManualEditNote ?? "";
        ClusterModeCombo.ItemsSource = new[] { "none", "pk", "period" };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            _stages = await _repo.GetTableStagesAsync(_row.TableId);
            StagesGrid.ItemsSource = _stages;

            var ownCols = await _repo.GetExcedeColumnsAsync(_excedeDatabase, _row.BronzeTableName);
            ChildKeyCombo.ItemsSource = ownCols.Select(c => c.Name).ToList();
            _ownDateColumns = ownCols.Where(c => IsDateType(c.SqlType)).Select(c => c.Name).ToList();
            ParentTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(_excedeDatabase)).ToList();

            var cfg = await _repo.GetParentConfigAsync(_row.BronzeTableName);
            UseParentDateCheck.IsChecked = cfg.UseParentDate;
            ChildKeyCombo.SelectedItem = cfg.ChildKeyColumn;
            if (!string.IsNullOrWhiteSpace(cfg.ParentTable))
            {
                ParentTableCombo.SelectedItem = cfg.ParentTable;
                SetParentColumns(await _repo.GetExcedeColumnsAsync(_excedeDatabase, cfg.ParentTable));
                ParentKeyCombo.SelectedItem = cfg.ParentKeyColumn;
                ParentWindowDateCombo.SelectedItem = cfg.ParentWindowDateColumn;
            }

            ClusterModeCombo.SelectedItem = string.IsNullOrWhiteSpace(cfg.ClusterMode) ? "none" : cfg.ClusterMode;
            RefreshClusterPeriodSource();
            ClusterPeriodDateCombo.SelectedItem = cfg.ClusterPeriodDateColumn;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Loading table metadata failed:\n\n" + ex.Message,
                "Edit table", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _loading = false;
            UpdateParentEnabled();
            UpdateClusterEnabled();
        }
    }

    // Parent key = any column; the window-date dropdown lists only DATE-typed parent columns.
    private void SetParentColumns(IReadOnlyList<BronzeColumn> cols)
    {
        ParentKeyCombo.ItemsSource = cols.Select(c => c.Name).ToList();
        _parentDateColumns = cols.Where(c => IsDateType(c.SqlType)).Select(c => c.Name).ToList();
        ParentWindowDateCombo.ItemsSource = _parentDateColumns;
    }

    // The cluster period date comes from the PARENT's date columns (date-less child) or the table's OWN (standalone).
    private void RefreshClusterPeriodSource()
    {
        var current = ClusterPeriodDateCombo.SelectedItem as string;
        var src = UseParentDateCheck.IsChecked == true ? _parentDateColumns : _ownDateColumns;
        ClusterPeriodDateCombo.ItemsSource = src;
        if (current != null && src.Contains(current))
        {
            ClusterPeriodDateCombo.SelectedItem = current;
        }
    }

    // DATE-family SQL Server types only -- excludes rowversion/timestamp (the binary TS column).
    private static bool IsDateType(string sqlType)
    {
        var t = (sqlType ?? "").Trim().ToLowerInvariant();
        var paren = t.IndexOf('(');
        if (paren >= 0)
        {
            t = t.Substring(0, paren).Trim();
        }
        return t is "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time";
    }

    private void UseParentDate_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        UpdateParentEnabled();
        RefreshClusterPeriodSource();   // period source switches own <-> parent
    }

    private void ClusterMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        UpdateClusterEnabled();
    }

    private void UpdateParentEnabled()
    {
        var on = UseParentDateCheck.IsChecked == true;
        ParentTableCombo.IsEnabled = on;
        ChildKeyCombo.IsEnabled = on;
        ParentKeyCombo.IsEnabled = on;
        ParentWindowDateCombo.IsEnabled = on;
    }

    private void UpdateClusterEnabled()
    {
        ClusterPeriodDateCombo.IsEnabled = (ClusterModeCombo.SelectedItem as string) == "period";
    }

    private async void ParentTable_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        ParentKeyCombo.ItemsSource = null;
        ParentWindowDateCombo.ItemsSource = null;
        _parentDateColumns = new();
        if (ParentTableCombo.SelectedItem is not string parent || string.IsNullOrWhiteSpace(parent))
        {
            RefreshClusterPeriodSource();
            return;
        }
        try
        {
            SetParentColumns(await _repo.GetExcedeColumnsAsync(_excedeDatabase, parent));
            RefreshClusterPeriodSource();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Loading parent columns failed:\n\n" + ex.Message,
                "Edit table", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        StagesGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (!int.TryParse(GroupSeqText.Text?.Trim(), out var groupSeq))
        {
            MessageBox.Show(this, "Group seq must be a whole number.", "Edit table",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var useParent = UseParentDateCheck.IsChecked == true;
        var parentTable = ParentTableCombo.SelectedItem as string ?? ParentTableCombo.Text?.Trim();
        var childKey = ChildKeyCombo.SelectedItem as string;
        var parentKey = ParentKeyCombo.SelectedItem as string;
        var parentDate = ParentWindowDateCombo.SelectedItem as string;
        if (useParent && (string.IsNullOrWhiteSpace(parentTable) || string.IsNullOrWhiteSpace(childKey)
                          || string.IsNullOrWhiteSpace(parentKey) || string.IsNullOrWhiteSpace(parentDate)))
        {
            MessageBox.Show(this, "Parent-date is on but not fully set (parent table, child key, parent key, parent window date).",
                "Edit table", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var clusterMode = ClusterModeCombo.SelectedItem as string ?? "none";
        var clusterPeriodDate = clusterMode == "period" ? ClusterPeriodDateCombo.SelectedItem as string : null;
        if (clusterMode == "period" && string.IsNullOrWhiteSpace(clusterPeriodDate))
        {
            MessageBox.Show(this, "Cluster by period needs a period date column.", "Edit table",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _row.GroupSeq = groupSeq;
        _row.ManuallyEdited = ManuallyEditedCheck.IsChecked == true;
        _row.ManualEditNote = string.IsNullOrWhiteSpace(ManualEditNoteText.Text) ? null : ManualEditNoteText.Text.Trim();

        ParentConfig = new ExcedeTableParentConfig
        {
            UseParentDate = useParent,
            ParentTable = useParent ? parentTable : null,
            ChildKeyColumn = useParent ? childKey : null,
            ParentKeyColumn = useParent ? parentKey : null,
            ParentWindowDateColumn = useParent ? parentDate : null,
            ClusterMode = clusterMode,
            ClusterPeriodDateColumn = clusterPeriodDate
        };

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
