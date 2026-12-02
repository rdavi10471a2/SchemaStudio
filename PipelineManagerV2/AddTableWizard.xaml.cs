using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using PipelineManagerV2.Configuration;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Guided "add a table" wizard — walks every pre-deploy aspect on its own screen and ends by deploying to DEV:
/// Step 1 pick pipeline + Excede table (Next writes the control-table row), Step 2 Columns, Step 3 Load config,
/// Step 4 Date window &amp; clustering, Step 5 Deploy / CI-CD. Steps 2-5 host the SAME editor controls the tree uses,
/// so there is one source of truth per aspect (and the Deploy editor's Generate / Publish is the actual deploy).
/// Edits are kept in the session as you go and persisted on each Next; test/prod are promoted later from the Release node.
/// </summary>
public partial class AddTableWizard : Window
{
    private const int PageTable = 0, PageColumns = 1, PageLoadConfig = 2, PageDate = 3, PageDeploy = 4;

    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private readonly string _schemaStudio;
    private int _step;
    private PipelineTableLakehouse? _createdRow;   // the row created on leaving step 1, so the editors have a table to load
    private IDirtyEditor? _currentDirty;           // the editor on the current page, when it can Save
    private bool _navigating;                      // one transition at a time — blocks double-clicks on Back/Next/Finish

    /// <summary>Set once the row is created — the table the shell should refresh to / open the Deploy node for.</summary>
    public string? AddedTableName { get; private set; }

    public AddTableWizard(PipelineRepository repo, string excedeDatabase, IEnumerable<Pipeline> pipelines, Pipeline? preselect = null)
    {
        _repo = repo;
        _excedeDatabase = excedeDatabase;
        _schemaStudio = AppSettings.Current.SchemaStudioConnectionString;
        InitializeComponent();

        var list = pipelines.ToList();
        PipelineCombo.ItemsSource = list;
        PipelineCombo.SelectedItem = (preselect is not null ? list.FirstOrDefault(p => p.PipelineId == preselect.PipelineId) : null) ?? list.FirstOrDefault();

        Loaded += async (_, _) => await LoadTablesAsync();
        _ = GoToStepAsync(PageTable);
    }

    private async Task LoadTablesAsync()
    {
        try { ExcedeTableCombo.ItemsSource = await _repo.GetExcedeTableNamesAsync(_excedeDatabase); }
        catch (Exception ex) { WizStatus.Text = "Could not load tables: " + ex.Message; }
    }

    private string SelectedTable => (ExcedeTableCombo.Text ?? "").Trim();

    private async Task GoToStepAsync(int step)
    {
        _step = step;
        bool tablePage = step == PageTable;
        Step1.Visibility = tablePage ? Visibility.Visible : Visibility.Collapsed;
        EditorHost.Visibility = tablePage ? Visibility.Collapsed : Visibility.Visible;

        (StepHeader.Text, StepSub.Text) = step switch
        {
            PageTable      => ("Step 1 of 5 — Table", "Which pipeline, and which Excede source table."),
            PageColumns    => ($"Step 2 of 5 — Columns  ·  {AddedTableName}", "Pick and label the columns carried through the medallion. Edits are kept as you go."),
            PageLoadConfig => ($"Step 3 of 5 — Load config  ·  {AddedTableName}", "Per-stage enable + initial load window. Set DEV's AllTime for the first full seed load."),
            PageDate       => ($"Step 4 of 5 — Date window & clustering  ·  {AddedTableName}", "Incremental date window, parent-date for a date-less child, clustering, and gold rebuild mode."),
            _              => ($"Step 5 of 5 — Deploy to DEV  ·  {AddedTableName}", "Generate & preview, then Publish to DEV. Test/prod are promoted later from the Release node.")
        };

        SetNavButtons();
        WizStatus.Text = "";

        if (!tablePage) await ShowEditorAsync(step);
    }

    // The resting state of the nav buttons for the current step. Both GoToStepAsync (after a move) and SetNavBusy(false)
    // (after a transition) go through here so the enabled/visible state is defined in exactly one place.
    private void SetNavButtons()
    {
        BackButton.IsEnabled = _step > PageTable;
        NextButton.Visibility = _step < PageDeploy ? Visibility.Visible : Visibility.Collapsed;
        NextButton.IsEnabled = true;
        FinishButton.Visibility = _step == PageDeploy ? Visibility.Visible : Visibility.Collapsed;
        FinishButton.IsEnabled = true;
    }

    // Lock the three nav buttons and show the overlay for the duration of a transition; restore the per-step state after.
    private void SetNavBusy(bool busy, string? text = null)
    {
        if (busy)
        {
            NavBusyText.Text = text ?? "Working…";
            NavBusy.Visibility = Visibility.Visible;
            BackButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            FinishButton.IsEnabled = false;
        }
        else
        {
            NavBusy.Visibility = Visibility.Collapsed;
            SetNavButtons();
        }
    }

    // Builds the real aspect editor for the page and loads it against the created table. Reusing the tree's editors keeps a
    // single source of truth per aspect; the Deploy editor (step 5) is where Generate / Publish actually deploys to DEV.
    private async Task ShowEditorAsync(int step)
    {
        _currentDirty = null;
        var table = AddedTableName!;
        switch (step)
        {
            case PageColumns:
                var ce = new ColumnEditorControl();
                ce.Configure(_repo, _excedeDatabase, _schemaStudio);
                EditorHost.Child = ce;
                _currentDirty = ce;
                await ce.LoadAsync(table);
                break;
            case PageLoadConfig:
                var se = new StageEditorControl();
                se.Configure(_repo);
                EditorHost.Child = se;
                _currentDirty = se;
                await se.LoadAsync(table);
                break;
            case PageDate:
                var pe = new ParentDateEditorControl();
                pe.Configure(_repo, _excedeDatabase);
                EditorHost.Child = pe;
                _currentDirty = pe;
                await pe.LoadAsync(table);
                break;
            case PageDeploy:
                var de = new DeployEditorControl();
                de.Configure(_repo);
                EditorHost.Child = de;
                await de.LoadAsync(table);
                break;
        }
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_navigating) return;   // one transition at a time — ignore a second click while a save / load is in flight
        _navigating = true;
        SetNavBusy(true, _step == PageTable ? "Adding…" : "Saving…");
        try
        {
            if (_step == PageTable)
            {
                if (!await CreateRowAsync()) return;
                await GoToStepAsync(PageColumns);
                return;
            }

            // Persist the current aspect before advancing. ParentDate returns false ONLY on a real validation error (and shows
            // its own message) → block. Column/Stage return false when there is nothing to persist yet, which is benign because
            // edits are also held in the session and read by the Deploy screen's Generate → allow advancing.
            if (_currentDirty is not null)
            {
                bool saved;
                try { saved = await _currentDirty.SaveAsync(); }
                catch (Exception ex) { WizStatus.Foreground = Brushes.Firebrick; WizStatus.Text = "Save failed: " + ex.Message; return; }
                if (!saved && _currentDirty is ParentDateEditorControl)
                {
                    WizStatus.Foreground = Brushes.Firebrick;
                    WizStatus.Text = "Complete the date / parent-date / clustering fields before continuing.";
                    return;
                }
            }
            await GoToStepAsync(_step + 1);
        }
        finally
        {
            _navigating = false;
            SetNavBusy(false);
        }
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_navigating || _step <= PageTable) return;
        _navigating = true;
        SetNavBusy(true, "Loading…");
        try { await GoToStepAsync(_step - 1); }
        finally
        {
            _navigating = false;
            SetNavBusy(false);
        }
    }

    // Creates the control-table row (same shape as the classic quick-add) so the aspect editors have a table to load. Once
    // created, the pipeline + table pickers lock — changing them would orphan the row; Cancel to stop and finish/delete it
    // later from the tree.
    private async Task<bool> CreateRowAsync()
    {
        if (_createdRow is not null) return true;   // already created (user went Back to step 1, then forward again)

        if (PipelineCombo.SelectedItem is not Pipeline pipeline) { WizStatus.Foreground = Brushes.Firebrick; WizStatus.Text = "Pick a pipeline."; return false; }
        var name = SelectedTable;
        if (name.Length == 0) { WizStatus.Foreground = Brushes.Firebrick; WizStatus.Text = "Pick an Excede table."; return false; }

        WizStatus.Foreground = Brushes.Gray;
        WizStatus.Text = "Adding…";
        try
        {
            var tables = await _repo.GetTablesLakehouseAsync();
            if (tables.Any(t => t.PipelineId == pipeline.PipelineId &&
                    string.Equals(t.BronzeTableName, name, StringComparison.OrdinalIgnoreCase)))
            {
                WizStatus.Foreground = Brushes.Firebrick;
                WizStatus.Text = $"{name} is already in {pipeline.PipelineName}.";
                return false;
            }
            var seq = tables.Where(t => t.PipelineId == pipeline.PipelineId)
                .Select(t => t.GroupSeq).DefaultIfEmpty(0).Max() + 10;
            var row = new PipelineTableLakehouse
            {
                PipelineName = pipeline.PipelineName,
                PipelineId = pipeline.PipelineId,
                BronzeTableName = name,
                GroupSeq = seq,
                Dms02LoadProc = ProcNaming.LoadProc(name),
                Dms02GetChangesProc = ProcNaming.GetChangesProc(name),
                LakehouseStagingTable = LakehouseSparkGen.StagingTable(name),
                LakehouseBronzeTable = LakehouseSparkGen.BronzeTable(name),
                LakehouseSilverTable = LakehouseSparkGen.SilverTable(name),
                NotebookName = LakehouseSparkGen.NotebookName(name)
            };
            await _repo.SaveTableLakehouseAsync(row);
            // Seed a baseline date config so the Date screen + generation have a starting point (editable on step 4).
            await _repo.SaveParentConfigAsync(name, new ExcedeTableParentConfig
            {
                DateColumn = null,
                Lookback = BronzeGen.DefaultLookback,
                ClusterMode = "none"
            });

            _createdRow = row;
            AddedTableName = name;
            PipelineCombo.IsEnabled = false;
            ExcedeTableCombo.IsEnabled = false;
            WizStatus.Foreground = Brushes.Gray;
            WizStatus.Text = "";
            return true;
        }
        catch (Exception ex)
        {
            WizStatus.Foreground = Brushes.Firebrick;
            WizStatus.Text = "Add failed: " + ex.Message;
            return false;
        }
    }

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (_navigating) return;   // don't close over an in-flight step transition
        _navigating = true;
        FinishButton.IsEnabled = false;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // A created row is left in place (pure-bootstrap: finish configuring it from the tree, or delete it there). The shell
        // refreshes the tree regardless of this result, so a row created mid-wizard still shows up.
        DialogResult = false;
        Close();
    }
}
