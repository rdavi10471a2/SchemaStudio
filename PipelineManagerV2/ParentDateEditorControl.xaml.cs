using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Parent-date + clustering + gold-mode editor for one table's catalog config (dbo._ExcedeETLTable). SESSION model: edits
/// are kept in-app (SessionEdits) as you make them — navigating away NEVER writes to the database — and are flushed to the DB
/// only when you Publish on the Deploy / CI-CD node (or click Save here). Generate reads the session copy, so a preview
/// reflects your unsaved choices. Same combos + enable logic + validation as the classic TableEditWindow.
/// </summary>
public partial class ParentDateEditorControl : UserControl, IDirtyEditor
{
    private const string NoDateOption = "(none — full table)";
    private PipelineRepository? _repo;
    private string _excedeDatabase = "";
    private string? _table;
    private bool _loading;
    private List<string> _ownDateColumns = new();
    private List<string> _parentDateColumns = new();

    public ParentDateEditorControl() => InitializeComponent();

    public void Configure(PipelineRepository repo, string excedeDatabase)
    {
        _repo = repo;
        _excedeDatabase = excedeDatabase;
    }

    // Always false: edits are kept in the SESSION as you make them, so navigating away never prompts and never writes to the
    // DB. The DB write happens only on Publish (Deploy / CI-CD) or an explicit Save here.
    public bool IsDirty => false;

    public async Task LoadAsync(string table)
    {
        if (_repo is null)
        {
            return;
        }
        _table = table;
        HeaderText.Text = $"{table}  ▸  Parent-date & clustering";
        BusyText.Text = $"Loading {table}…";
        BusyOverlay.Visibility = Visibility.Visible;
        _loading = true;
        try
        {
            ClusterModeCombo.ItemsSource = new[] { "none", "pk", "period" };
            var ownCols = await _repo.GetExcedeColumnsAsync(_excedeDatabase, table);
            ChildKeyCombo.ItemsSource = ownCols.Select(c => c.Name).ToList();
            _ownDateColumns = ownCols.Where(c => IsDateType(c.SqlType)).Select(c => c.Name).ToList();
            DateFieldCombo.ItemsSource = new[] { NoDateOption }.Concat(_ownDateColumns).ToList();
            LookbackCombo.ItemsSource = BronzeGen.LookbackOptions;
            ParentTableCombo.ItemsSource = (await _repo.GetExcedeTableNamesAsync(_excedeDatabase)).ToList();

            // Prefer this session's PENDING (unsaved) config so re-entering the node shows it; else the saved DB config.
            var cfg = SessionEdits.GetParentConfig(table) ?? await _repo.GetParentConfigAsync(table);
            DateFieldCombo.SelectedItem = !string.IsNullOrWhiteSpace(cfg.DateColumn) && _ownDateColumns.Contains(cfg.DateColumn)
                ? cfg.DateColumn : NoDateOption;
            LookbackCombo.SelectedValue = string.IsNullOrWhiteSpace(cfg.Lookback) ? BronzeGen.DefaultLookback : cfg.Lookback;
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
            GoldDropCreateCheck.IsChecked = cfg.GoldDropCreate;
        }
        catch (Exception ex)
        {
            HeaderText.Text = $"{table}  ▸  Parent-date — load failed: {ex.Message}";
        }
        finally
        {
            _loading = false;
            UpdateParentEnabled();
            UpdateClusterEnabled();
            UpdateStatus();
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // Explicit Save: validates, writes to the DB, and clears the session copy (the DB is now authoritative). Publish does the
    // same flush — this button is the "apply this config now without a full Publish" escape hatch.
    public async Task<bool> SaveAsync()
    {
        if (_repo is null || _table is null)
        {
            return false;
        }

        var useParent = UseParentDateCheck.IsChecked == true;
        var parentTable = ParentTableCombo.SelectedItem as string ?? ParentTableCombo.Text?.Trim();
        var childKey = ChildKeyCombo.SelectedItem as string;
        var parentKey = ParentKeyCombo.SelectedItem as string;
        var parentDate = ParentWindowDateCombo.SelectedItem as string;
        if (useParent && (string.IsNullOrWhiteSpace(parentTable) || string.IsNullOrWhiteSpace(childKey)
                          || string.IsNullOrWhiteSpace(parentKey) || string.IsNullOrWhiteSpace(parentDate)))
        {
            MessageBox.Show("Parent-date is on but not fully set (parent table, child key, parent key, parent window date).",
                "Parent-date", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var clusterMode = ClusterModeCombo.SelectedItem as string ?? "none";
        var clusterPeriodDate = clusterMode == "period" ? ClusterPeriodDateCombo.SelectedItem as string : null;
        if (clusterMode == "period" && string.IsNullOrWhiteSpace(clusterPeriodDate))
        {
            MessageBox.Show("Cluster by period needs a period date column.", "Clustering",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var cfg = new ExcedeTableParentConfig
        {
            UseParentDate = useParent,
            ParentTable = useParent ? parentTable : null,
            ChildKeyColumn = useParent ? childKey : null,
            ParentKeyColumn = useParent ? parentKey : null,
            ParentWindowDateColumn = useParent ? parentDate : null,
            DateColumn = (DateFieldCombo.SelectedItem as string) == NoDateOption ? null : DateFieldCombo.SelectedItem as string,
            Lookback = LookbackCombo.SelectedValue as string,
            ClusterMode = clusterMode,
            ClusterPeriodDateColumn = clusterPeriodDate
        };
        try
        {
            await _repo.SaveParentConfigAsync(_table, cfg);
            await _repo.SaveGoldDropCreateAsync(_table, GoldDropCreateCheck.IsChecked == true);
            SessionEdits.ClearParentConfig(_table);
            UpdateStatus(saved: true);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed: " + ex.Message;
            return false;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    // Keep the current controls in the session (never lost on navigation, never written to the DB until Publish / Save).
    private void StashSession()
    {
        if (_loading || _table is null)
        {
            return;
        }
        SessionEdits.SetParentConfig(_table, BuildCurrentConfig());
        UpdateStatus();
    }

    private ExcedeTableParentConfig BuildCurrentConfig()
    {
        var useParent = UseParentDateCheck.IsChecked == true;
        var clusterMode = ClusterModeCombo.SelectedItem as string ?? "none";
        return new ExcedeTableParentConfig
        {
            UseParentDate = useParent,
            ParentTable = useParent ? (ParentTableCombo.SelectedItem as string ?? ParentTableCombo.Text?.Trim()) : null,
            ChildKeyColumn = useParent ? ChildKeyCombo.SelectedItem as string : null,
            ParentKeyColumn = useParent ? ParentKeyCombo.SelectedItem as string : null,
            ParentWindowDateColumn = useParent ? ParentWindowDateCombo.SelectedItem as string : null,
            DateColumn = (DateFieldCombo.SelectedItem as string) == NoDateOption ? null : DateFieldCombo.SelectedItem as string,
            Lookback = LookbackCombo.SelectedValue as string,
            ClusterMode = clusterMode,
            ClusterPeriodDateColumn = clusterMode == "period" ? ClusterPeriodDateCombo.SelectedItem as string : null,
            GoldDropCreate = GoldDropCreateCheck.IsChecked == true
        };
    }

    private void SetParentColumns(IReadOnlyList<BronzeColumn> cols)
    {
        ParentKeyCombo.ItemsSource = cols.Select(c => c.Name).ToList();
        _parentDateColumns = cols.Where(c => IsDateType(c.SqlType)).Select(c => c.Name).ToList();
        ParentWindowDateCombo.ItemsSource = _parentDateColumns;
    }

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
        RefreshClusterPeriodSource();
        StashSession();
    }

    private void ClusterMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        UpdateClusterEnabled();
        StashSession();
    }

    private void Combo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            StashSession();
        }
    }

    private void GoldMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            StashSession();
        }
    }

    private async void ParentTable_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _repo is null)
        {
            return;
        }
        ParentKeyCombo.ItemsSource = null;
        ParentWindowDateCombo.ItemsSource = null;
        _parentDateColumns = new();
        if (ParentTableCombo.SelectedItem is not string parent || string.IsNullOrWhiteSpace(parent))
        {
            RefreshClusterPeriodSource();
            StashSession();
            return;
        }
        try
        {
            SetParentColumns(await _repo.GetExcedeColumnsAsync(_excedeDatabase, parent));
            RefreshClusterPeriodSource();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Loading parent columns failed:\n\n" + ex.Message, "Parent-date",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        StashSession();
    }

    private void UpdateParentEnabled()
    {
        var on = UseParentDateCheck.IsChecked == true;
        ParentTableCombo.IsEnabled = on;
        ChildKeyCombo.IsEnabled = on;
        ParentKeyCombo.IsEnabled = on;
        ParentWindowDateCombo.IsEnabled = on;
        // Explain WHY the four fields are greyed, so an empty+disabled field doesn't read as "I forgot to fill this in".
        ParentDateHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        ParentDateHint.Text = on
            ? ""
            : "The fields below are off because \"Window this table by a parent's date\" is unchecked — only a date-less child table needs them. Nothing to fill in here otherwise.";
    }

    private void UpdateClusterEnabled()
    {
        var period = (ClusterModeCombo.SelectedItem as string) == "period";
        ClusterPeriodDateCombo.IsEnabled = period;
        ClusterPeriodHint.Visibility = period ? Visibility.Collapsed : Visibility.Visible;
        ClusterPeriodHint.Text = period
            ? ""
            : "Off because \"Cluster by\" isn't set to \"period\" — a period date column is only needed for period clustering.";
    }

    private void UpdateStatus(bool saved = false) =>
        StatusText.Text = saved
            ? "Saved to the database."
            : (_table is not null && SessionEdits.HasParentConfig(_table)
                ? "Pending — saved to the DB when you Publish (or Save)."
                : "Saved.");
}
