using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PipelineManagerV2.Configuration;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// PREVIEW shell: a unified navigator tree (pipelines -> tables -> editable aspects) on the left, and a detail host on the
/// right that swaps in the selected node's editor. Increment 1 wires the tree from the live control tables and makes the
/// Columns node real (read-only); the other aspect nodes show a placeholder until their editors are migrated. Runs
/// alongside the classic MainWindow, which is unchanged.
/// </summary>
public partial class StudioShellWindow : Window
{
    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private readonly string _schemaStudio;
    private ShellNode? _currentNode;   // the selected tree node — drives the context "?" help target

    public StudioShellWindow()
    {
        _repo = new PipelineRepository(AppSettings.Current.ConnectionString);
        _excedeDatabase = AppSettings.Current.ExcedeDatabase;
        _schemaStudio = AppSettings.Current.SchemaStudioConnectionString;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            // The window is already painted here — gate on the DB NOW (not in OnStartup) so the user sees the app running
            // instead of staring at nothing during a connect timeout. On a hard failure after retries, close the app.
            StatusText.Text = "Connecting to the database…";
            if (!await EnsureDatabaseReachableAsync())
            {
                Application.Current.Shutdown();
                return;
            }
            StatusText.Text = "Pipeline navigator — pick a pipeline or table on the left; open a table's aspect nodes to configure and deploy.";

            await BuildTreeAsync();
            // One-time Fabric sign-in AFTER the screen is up, cached for every later use — so clicking a table / CI-CD node
            // never prompts. Only when Fabric is configured; declining it just means node checks won't auto-run.
            if (!string.IsNullOrWhiteSpace(AppSettings.Current.FabricWorkspaceId))
            {
                await DeployEditorControl.PrimeFabricAsync();
            }
        };
    }

    // DB connectivity gate, run from Loaded (window already visible). Up to 3 attempts; the test runs OFF the UI thread (short
    // connect timeout) so the window stays responsive. A dialog BETWEEN failures lets the user connect (VPN / server) and Retry;
    // Cancel or the 3rd failure returns false → the caller closes the app.
    private async Task<bool> EnsureDatabaseReachableAsync()
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            string error;
            try
            {
                await Task.Run(() => _repo.TestConnection());   // 5s connect timeout, off the UI thread
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (attempt == maxAttempts)
            {
                MessageBox.Show(this,
                    $"Could not connect to the database after {maxAttempts} attempts.\n\n{error}\n\nThe application will now close.",
                    "Database unavailable — closing", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            var choice = MessageBox.Show(this,
                $"Could not connect to the database (attempt {attempt} of {maxAttempts}).\n\n{error}\n\n"
                + "Connect to the database (e.g. VPN / server), then click Retry.  Cancel closes the app.",
                "Database unavailable", MessageBoxButton.RetryCancel, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Retry)
            {
                return false;
            }
        }
        return false;
    }

    private async Task BuildTreeAsync()
    {
        try
        {
            var pipelines = await _repo.GetPipelinesLakehouseAsync();
            var tables = await _repo.GetTablesLakehouseAsync();
            var roots = new ObservableCollection<ShellNode>();
            foreach (var p in pipelines)
            {
                var pNode = new ShellNode(ShellNodeKind.Pipeline, p.PipelineName) { IsExpanded = true, Pipeline = p };
                foreach (var t in tables.Where(t => t.PipelineId == p.PipelineId).OrderBy(t => t.GroupSeq))
                {
                    pNode.Children.Add(BuildTableNode(t));
                }
                roots.Add(pNode);
            }
            Nav.ItemsSource = roots;

            HeaderText.Text = roots.Count == 0
                ? "No pipelines yet — create one with \"New pipeline…\"."
                : $"{pipelines.Count} pipeline(s) · {tables.Count} table(s)";
        }
        catch (Exception ex)
        {
            HeaderText.Text = "Load failed: " + ex.Message;
        }
    }

    private static ShellNode BuildTableNode(PipelineTableLakehouse t)
    {
        var table = t.BronzeTableName;
        var node = new ShellNode(ShellNodeKind.Table, t.ManuallyEdited ? "🔒 " + table : table) { TableName = table, TableRow = t };
        node.Children.Add(new ShellNode(ShellNodeKind.Columns, "Columns") { TableName = table });
        // Load config is a single leaf — its editor shows all stages (Dev/Test/Prod) in one grid, so no per-stage children.
        node.Children.Add(new ShellNode(ShellNodeKind.LoadConfig, "Load config") { TableName = table });
        node.Children.Add(new ShellNode(ShellNodeKind.ParentDate, "Date window") { TableName = table });
        node.Children.Add(new ShellNode(ShellNodeKind.Clustering, "Clustering") { TableName = table });
        node.Children.Add(new ShellNode(ShellNodeKind.Deploy, "Deploy / CI-CD") { TableName = table });
        node.Children.Add(new ShellNode(ShellNodeKind.Release, "Release (test/prod)") { TableName = table });
        return node;
    }

    private async void Nav_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // Auto-save any unsaved editor changes SILENTLY when leaving a node — no prompt (the "Save your choices?" dialog was
        // confusing). Column choices never report dirty (they're session-cached and committed on Publish); the parent-date /
        // clustering / stage editors save their config to the control DB here. Their headers explain this.
        if (DetailHost.Child is IDirtyEditor current && current.IsDirty)
        {
            await current.SaveAsync();
        }

        if (e.NewValue is not ShellNode node)
        {
            return;
        }
        _currentNode = node;
        switch (node.Kind)
        {
            case ShellNodeKind.Columns:
                await ShowColumnsAsync(node.TableName!);
                break;
            case ShellNodeKind.LoadConfig:
            case ShellNodeKind.Stage:
                await ShowStagesAsync(node.TableName!);
                break;
            case ShellNodeKind.ParentDate:
            case ShellNodeKind.Clustering:
                await ShowParentDateAsync(node.TableName!);
                break;
            case ShellNodeKind.Deploy:
                await ShowDeployAsync(node.TableName!);
                break;
            case ShellNodeKind.Release:
                await ShowReleaseAsync(node.TableName!);
                break;
            case ShellNodeKind.Pipeline:
                ShowPipeline(node.Pipeline);
                break;
            case ShellNodeKind.Table:
                ShowTable(node);
                break;
            default:
                ShowPlaceholder($"{node.TableName} ▸ {node.Title}", "Editor migrates here in the next increment.");
                break;
        }
    }

    private void ShowPlaceholder(string title, string body)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = body, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
        DetailHost.Child = panel;
    }

    // Selecting a pipeline node shows a small management panel: rename / change workspace (Edit) and Delete. Pure control-table
    // edits — no database tables or Fabric items are touched.
    private void ShowPipeline(Pipeline? pipeline)
    {
        if (pipeline is null)
        {
            ShowPlaceholder("Pipeline", "Pipeline — expand it to its tables.");
            return;
        }
        var panel = new StackPanel { MaxWidth = 540, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = pipeline.PipelineName, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(new TextBlock
        {
            Text = "Lakehouse pipeline"
                   + (string.IsNullOrWhiteSpace(pipeline.WorkspaceName) ? "" : $"  ·  workspace: {pipeline.WorkspaceName}")
                   + (pipeline.Enabled ? "" : "  ·  DISABLED"),
            Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap
        });
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        var edit = new Button { Content = "Edit…", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Rename the pipeline / change its workspace or enabled flag." };
        edit.Click += async (_, _) => await EditPipelineAsync(pipeline);
        var delete = new Button { Content = "Delete…", Padding = new Thickness(14, 4, 14, 4), ToolTip = "Delete this pipeline (only when it has no tables)." };
        delete.Click += async (_, _) => await DeletePipelineAsync(pipeline);
        bar.Children.Add(edit);
        bar.Children.Add(delete);
        panel.Children.Add(bar);
        panel.Children.Add(new TextBlock
        {
            Text = "Add tables with the \"Add a table\" box on the left; open a table's aspect nodes (Columns, Deploy / CI-CD, …) to configure and deploy it.",
            Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0)
        });
        DetailHost.Child = panel;
    }

    private async Task EditPipelineAsync(Pipeline pipeline)
    {
        var original = pipeline.PipelineName;
        if (new PipelineEditWindow(pipeline) { Owner = this }.ShowDialog() != true)
        {
            return;
        }
        try
        {
            // Block colliding with a DIFFERENT existing pipeline's name (the dialog already blocks the blank/placeholder name).
            var all = await _repo.GetPipelinesLakehouseAsync();
            if (all.Any(p => p.PipelineId != pipeline.PipelineId && string.Equals(p.PipelineName, pipeline.PipelineName, StringComparison.OrdinalIgnoreCase)))
            {
                pipeline.PipelineName = original;   // revert the in-memory edit; nothing saved
                StatusText.Text = $"A pipeline named \"{pipeline.PipelineName}\" already exists — rename not saved.";
                return;
            }
            await _repo.SavePipelineLakehouseAsync(pipeline);
            await BuildTreeAsync();
            StatusText.Text = $"Updated pipeline \"{pipeline.PipelineName}\".";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save pipeline failed: " + ex.Message;
        }
    }

    private async Task DeletePipelineAsync(Pipeline pipeline)
    {
        try
        {
            var count = pipeline.PipelineId != 0 ? await _repo.GetTableCountForPipelineLakehouseAsync(pipeline.PipelineName) : 0;
            if (count > 0)
            {
                MessageBox.Show(this,
                    $"\"{pipeline.PipelineName}\" has {count} table(s). Remove its tables first (Tables by pipeline…), then delete the pipeline.",
                    "Delete pipeline", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (MessageBox.Show(this,
                    $"Delete pipeline \"{pipeline.PipelineName}\"?\n\nThis removes it from the control table only — no database tables or Fabric items are touched.",
                    "Delete pipeline", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }
            await _repo.DeletePipelineLakehouseAsync(pipeline.PipelineId);
            ShowPlaceholder("Pipeline deleted", $"\"{pipeline.PipelineName}\" was removed.");
            await BuildTreeAsync();
            StatusText.Text = $"Deleted pipeline \"{pipeline.PipelineName}\".";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Delete pipeline failed: " + ex.Message;
        }
    }

    // Selecting a table node shows a small management panel — Remove from pipeline + Lock / Unlock — plus the aspect hint.
    // Like the pipeline panel, these are control-table edits only (Remove leaves the deployed items in place).
    private void ShowTable(ShellNode node)
    {
        var row = node.TableRow;
        var locked = row?.ManuallyEdited == true;
        var panel = new StackPanel { MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = node.TableName ?? node.Title, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(new TextBlock
        {
            Text = locked
                ? "Deployed to the dev workspace (bootstrapped). Regenerating DROPs and recreates this table's objects — which may already exist in test/prod — so it isn't done lightly. Unlock only to make deliberate changes."
                    + (string.IsNullOrWhiteSpace(row!.ManualEditNote) ? "" : $"  Note: {row.ManualEditNote}")
                : "Pick an aspect below: Columns, Load config, Date window, Clustering, Deploy / CI-CD.",
            Foreground = locked ? Brushes.DarkOrange : Brushes.Gray, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap
        });
        if (row is not null)
        {
            var bar = new WrapPanel();   // wraps to a second row rather than overflowing the panel
            var remove = new Button
            {
                Content = "Remove from pipeline", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "Remove this table's control-table entry. Deployed items (notebook, lakehouse tables/data, SQL) are LEFT in place."
            };
            remove.Click += async (_, _) => await RemoveTableAsync(row);
            var lockBtn = new Button
            {
                Content = locked ? "Unlock" : "Lock…", Padding = new Thickness(14, 4, 14, 4),
                ToolTip = locked
                    ? "Unlock to allow regeneration again — which DROPs and recreates this table's objects. Deliberate changes only."
                    : "Mark the table as bootstrapped/deployed so the generator won't regenerate it (asks for an optional note)."
            };
            lockBtn.Click += async (_, _) => await ToggleLockAsync(node);
            var resolveNb = new Button
            {
                Content = "Resolve notebook GUIDs", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Sign in to Fabric and fill each stage's notebook GUID for this table BY NAME (nb_<table>_Lakehouse) into "
                    + "_ExcedeETLTableStage, so the promoted pipeline runs that stage's own notebook. No GUID typing. Needs the stage "
                    + "Workspace Ids set (Settings ▸ CI-CD) and the _ExcedeETLTableStage.NotebookId column."
            };
            resolveNb.Click += async (_, _) => await ResolveNotebookGuidsAsync(row);
            var relatedHost = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            var findRelated = new Button
            {
                Content = "Deployment status", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Show what's deployed for this table in EACH stage (dev/test/prod) across the Fabric layers — lakehouse "
                    + "bronze/silver + gold warehouse — plus whether each stage's notebook matches dev's, and the same per-stage "
                    + "layer status for its FK-related tables (so dependencies can be built first)."
            };
            findRelated.Click += async (_, _) => await FindRelatedTablesAsync(node.TableName ?? row.BronzeTableName, relatedHost);
            var viewDeployed = new Button
            {
                Content = "View deployed defs", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "View the DEPLOYED definition of this table's objects, read live from the databases: DMS02 bronze (table + "
                    + "Load/GetChanges procs) and the gold warehouse (staging + gold tables + MergeWH proc). Procs are verbatim "
                    + "(OBJECT_DEFINITION); tables are reconstructed from the catalog (no SMO). Read-only."
            };
            viewDeployed.Click += (_, _) => new DeployedDefinitionsWindow(node.TableName ?? row.BronzeTableName, _repo) { Owner = this }.Show();
            bar.Children.Add(remove);
            bar.Children.Add(lockBtn);
            bar.Children.Add(resolveNb);
            bar.Children.Add(findRelated);
            bar.Children.Add(viewDeployed);
            panel.Children.Add(bar);

            // Deploy the generated WAREHOUSE DDL to a chosen stage's warehouse (the Fabric deployment pipeline makes the
            // warehouse ITEM; the app pushes the objects on demand). The stage picker fills from _Stage (CI-CD tab).
            var whBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            whBar.Children.Add(new TextBlock { Text = "Deploy warehouse DDL to:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            var stageCombo = new ComboBox { MinWidth = 130, VerticalAlignment = VerticalAlignment.Center, DisplayMemberPath = "StageName" };
            var deployWh = new Button
            {
                Content = "Deploy warehouse DDL", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false,
                ToolTip = "Apply this table's generated warehouse SQL (staging table + gold table + MergeWH proc) to the chosen "
                    + "stage's warehouse, via that stage's endpoint. DROP + CREATE — the tables are recreated. The warehouse item "
                    + "must already exist in that stage (created by the Fabric deployment pipeline)."
            };
            deployWh.Click += async (_, _) => { if (stageCombo.SelectedItem is StageTarget st) await DeployWarehouseToStageAsync(row.BronzeTableName, st); };
            if (locked) deployWh.ToolTip = "Locked (bootstrapped) — warehouse DDL deploy is disabled. Unlock the table to deploy.";
            whBar.Children.Add(stageCombo);
            whBar.Children.Add(deployWh);
            panel.Children.Add(whBar);
            _ = LoadStageComboAsync(stageCombo, deployWh, enableButton: !locked);   // a locked (bootstrapped) table doesn't deploy
            panel.Children.Add(relatedHost);   // "Find related tables" renders its results here
        }
        DetailHost.Child = panel;
    }

    private bool _deployStatusBusy;   // guards against overlapping runs (re-clicks) that would otherwise double-render the results

    // Shows, for THIS table, what's deployed in EACH stage (dev/test/prod) across the Fabric layers — lakehouse bronze + silver
    // (OneLake table API against that stage's lakehouse) and gold (SQL OBJECT_ID against that stage's warehouse) — plus whether
    // each stage's NOTEBOOK code matches dev's. Its FK-related tables are listed for DEV ONLY, as a reference of future work.
    // The spinner stays up for the WHOLE check (results are built off-screen and swapped in at the end, so a slow consent /
    // Fabric call never leaves the panel blank, and a re-click can't double-render). Everything degrades to "?" on timeout.
    private async Task FindRelatedTablesAsync(string table, Panel host)
    {
        if (_deployStatusBusy) return;   // a check is already running — ignore the re-click
        _deployStatusBusy = true;
        host.Children.Clear();
        var spinner = new StackPanel { Orientation = Orientation.Horizontal };
        spinner.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 160, Height = 4, VerticalAlignment = VerticalAlignment.Center });
        spinner.Children.Add(new TextBlock { Text = "   Checking dev / test / prod…", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
        host.Children.Add(spinner);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));   // never hang: a slow/unauthorized Fabric call resolves to "?" (compare does per-stage notebook getDefinition)
        var results = new StackPanel();   // built off-screen; the spinner stays in `host` until this is swapped in atomically
        try
        {
            var fks = await _repo.GetExcedeForeignKeysAsync(_excedeDatabase, table);
            var related = fks
                .GroupBy(f => f.ReferencedTable, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var stages = await _repo.GetStageTargetsAsync();
            if (stages.Count == 0)
            {
                host.Children.Clear();
                host.Children.Add(new TextBlock { Text = "No stage targets configured (Settings ▸ CI-CD).", Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
                StatusText.Text = $"{table}: no dev/test/prod targets set.";
                return;
            }

            var bronzeSchema = LakehouseSparkGen.BronzeTable("x").Split('.')[0];
            var silverSchema = LakehouseSparkGen.SilverTable("x").Split('.')[0];

            // The main table needs every stage; related tables are reported for DEV only, so DEV's sets must cover them too.
            var reportTables = new List<string> { table };
            reportTables.AddRange(related.Select(g => g.Key));
            string LhName(string t) => LakehouseSparkGen.BronzeTable(t).Split('.')[1];

            // The RESOLVED per-stage notebook GUIDs ("Resolve notebook GUIDs" → _ExcedeETLTableStage.NotebookId). Preferred over
            // a live name lookup so the compare targets the exact item the promoted pipeline runs.
            var tableId = await _repo.GetExcedeTableIdAsync(table);
            var stageNotebookIds = tableId > 0 ? await _repo.GetStageNotebookIdsAsync(tableId) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var diagnostics = new List<string>();   // why any check returned "?" (Fabric/OneLake/SQL failures) — surfaced at the bottom

            // Self-correct FIRST: any stage MISSING its resolved notebook GUID — look the notebook up by name
            // (nb_<table>_Lakehouse) in that stage's workspace and PERSIST it (_ExcedeETLTableStage.NotebookId), so the compare
            // AND the promoted pipeline target the exact item. Runs before the rest of the checks.
            if (DeployEditorControl.FabricPrimed)
            {
                var selfCorrected = 0;
                foreach (var s in stages)
                {
                    var code = s.StageCode ?? "";
                    if (string.IsNullOrWhiteSpace(s.WorkspaceId)) continue;
                    if (stageNotebookIds.TryGetValue(code, out var have) && !string.IsNullOrWhiteSpace(have)) continue;   // already resolved
                    try
                    {
                        var resolved = await DeployEditorControl.SharedFabric().FindNotebookIdByNameAsync(s.WorkspaceId!, LakehouseSparkGen.NotebookName(table), cts.Token);
                        if (!string.IsNullOrWhiteSpace(resolved))
                        {
                            await _repo.SetStageNotebookIdAsync(table, code, resolved!);
                            stageNotebookIds[code] = resolved!;
                            selfCorrected++;
                        }
                    }
                    catch (Exception ex) { diagnostics.Add($"Resolve notebook ({s.StageName ?? code}): {ex.Message}"); }
                }
                if (selfCorrected > 0) StatusText.Text = $"{table}: self-corrected {selfCorrected} missing notebook GUID(s).";
            }

            var perStage = new List<StageCheck>();
            string? devKey = null;
            foreach (var s in stages)
            {
                var lakehouseReady = DeployEditorControl.FabricPrimed
                    && !string.IsNullOrWhiteSpace(s.WorkspaceId) && !string.IsNullOrWhiteSpace(s.LakehouseId);
                var bronze = lakehouseReady ? await SafeLakehouseTablesAsync(s.WorkspaceId!, s.LakehouseId!, bronzeSchema, diagnostics, cts.Token) : null;
                var silver = lakehouseReady ? await SafeLakehouseTablesAsync(s.WorkspaceId!, s.LakehouseId!, silverSchema, diagnostics, cts.Token) : null;

                HashSet<string>? goldMissing = null;
                if (!string.IsNullOrWhiteSpace(s.WarehouseEndpoint) && AppSettings.Current.HasGoldWarehouseConnection)
                {
                    var conn = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.GoldWarehouseConnectionResolved)
                    { DataSource = s.WarehouseEndpoint }.ConnectionString;
                    goldMissing = await SafeMissingObjectsAsync(new PipelineRepository(conn), reportTables.Select(n => "dbo." + n), diagnostics, $"Gold warehouse ({s.StageName ?? s.StageCode})");
                }

                // Notebook (this table only): prefer the RESOLVED per-stage id, else a live name lookup. An id means it EXISTS.
                // The code compare runs BY DEFAULT — fetch the notebook's code (getDefinition is a long-running op; generous cap)
                // and key it for the "= dev / differs" diff. Only a hard fetch failure leaves it uncompared → "present".
                string? nbKey = null; var nbExists = false;
                if (DeployEditorControl.FabricPrimed && !string.IsNullOrWhiteSpace(s.WorkspaceId))
                {
                    try
                    {
                        var id = stageNotebookIds.TryGetValue(s.StageCode ?? "", out var resolvedId) && !string.IsNullOrWhiteSpace(resolvedId)
                            ? resolvedId
                            : await DeployEditorControl.SharedFabric().FindNotebookIdByNameAsync(s.WorkspaceId!, LakehouseSparkGen.NotebookName(table), cts.Token);
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            nbExists = true;
                            try
                            {
                                using var defCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                defCts.CancelAfter(TimeSpan.FromSeconds(25));
                                nbKey = DeployEditorControl.NotebookCompareKey(await DeployEditorControl.SharedFabric().GetDefinitionAsync(s.WorkspaceId!, id!, defCts.Token));
                            }
                            catch (Exception ex) { diagnostics.Add($"Notebook code ({s.StageName ?? s.StageCode}): {ex.Message}"); /* exists, code not fetched → "code not compared" */ }
                        }
                    }
                    catch { /* existence unknown */ }
                }

                var isDev = string.Equals(s.StageCode, "dev", StringComparison.OrdinalIgnoreCase);
                if (isDev && nbExists) devKey = nbKey;
                perStage.Add(new StageCheck(s, bronze, silver, goldMissing, nbKey, nbExists, isDev));
            }

            // Section 1 — this table, one line per stage: LH-bronze · LH-silver · Gold · notebook-vs-dev.
            results.Children.Add(new TextBlock
            {
                Text = $"{table} — deployed per stage (✓ deployed · ✗ no · ? unknown):",
                FontWeight = FontWeights.Bold, Margin = new Thickness(0, 4, 0, 4), TextWrapping = TextWrapping.Wrap
            });
            foreach (var sc in perStage)
            {
                var line = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
                line.Inlines.Add(new Run((sc.Stage.StageName ?? sc.Stage.StageCode ?? "stage") + "   ") { FontWeight = FontWeights.SemiBold });
                AppendStageLayers(line, sc, LhName(table), table);
                line.Inlines.Add(new Run("  ·  "));
                AppendNotebookBadge(line, sc, devKey);
                results.Children.Add(line);
            }

            // Section 2 — related tables checked in DEV ONLY, as a reference of future work (dependencies/dims to build first).
            var dev = perStage.FirstOrDefault(sc => sc.IsDev) ?? perStage[0];
            var devName = dev.Stage.StageName ?? dev.Stage.StageCode ?? "dev";
            results.Children.Add(new TextBlock
            {
                Text = related.Count == 0 ? "No foreign keys declared on this table." : $"Related tables ({related.Count}) — checked in {devName} ONLY:",
                FontWeight = FontWeights.Bold, Margin = new Thickness(0, 12, 0, 4), TextWrapping = TextWrapping.Wrap
            });
            if (related.Count > 0)
            {
                results.Children.Add(new TextBlock
                {
                    Text = $"The LH-bronze / LH-silver / Gold status below is for {devName} only — NOT test/prod. It's a reference of dependencies still to build.",
                    Foreground = Brushes.Gray, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5)
                });
            }

            // The silver surrogate key each FK generates (SilverKeyPlanner — the same planner generation uses), so each related
            // table also shows the *_SK_PBI column its relationship produces in silver.
            var pk = await _repo.GetExcedePrimaryKeyColumnsAsync(_excedeDatabase, table);
            var surrogates = SilverKeyPlanner.Build(table, pk, fks);
            foreach (var g in related)
            {
                var rt = g.Key;
                var cols = string.Join(", ", g.SelectMany(f => f.Columns.Select(c => c.Local)).Distinct(StringComparer.OrdinalIgnoreCase));
                var line = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
                line.Inlines.Add(new Run(rt + "   ") { FontWeight = FontWeights.SemiBold });
                line.Inlines.Add(new Run($"{devName}  ") { Foreground = Brushes.Gray });
                AppendStageLayers(line, dev, LhName(rt), rt);
                var surrogateNames = surrogates
                    .Where(sgk => !sgk.IsPrimaryKey && g.Any(f => sgk.Columns.SequenceEqual(f.Columns.Select(c => c.Local), StringComparer.OrdinalIgnoreCase)))
                    .Select(sgk => sgk.OutputName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                line.Inlines.Add(new Run(surrogateNames.Count > 0
                    ? $"    (via {cols}  →  key: {string.Join(", ", surrogateNames)})"
                    : $"    (via {cols})") { Foreground = Brushes.Gray });
                results.Children.Add(line);
            }

            results.Children.Add(new TextBlock
            {
                Text = "LH-bronze / LH-silver = the stage's lakehouse (OneLake table API); Gold = the stage's warehouse (SQL). ? = that stage's target isn't set (Settings ▸ CI-CD) or Fabric isn't signed in. Notebook: Dev is the baseline; a stage reads “present · no code diff” when its code matches Dev, “present · differs” (click view diff) when it doesn't, “missing” when not deployed. The diff is computed by comparing the notebook code itself — Fabric's CI/CD API exposes no per-item difference. Related tables show DEV only — a reference of dependencies still to build.",
                Foreground = Brushes.Gray, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
            });

            if (diagnostics.Count > 0)
            {
                results.Children.Add(new TextBlock
                {
                    Text = "⚠ Some checks show “?” because a Fabric / OneLake / SQL call failed:   "
                        + string.Join("    ·    ", diagnostics.Distinct().Take(5))
                        + "\nIf this is widespread, the Fabric sign-in likely expired (the app signs in once at startup) — restart the app to re-authenticate.",
                    Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                });
            }

            host.Children.Clear();      // swap the spinner for the finished results in one shot
            host.Children.Add(results);
            StatusText.Text = $"{table}: checked {stages.Count} stage(s) across lakehouse + warehouse.";
        }
        catch (Exception ex)
        {
            host.Children.Clear();
            host.Children.Add(new TextBlock { Text = "Stage check failed: " + ex.Message, Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap });
        }
        finally
        {
            _deployStatusBusy = false;
        }
    }

    // One stage's fetched existence sets + notebook compare state. Bronze/Silver = lakehouse table-name sets (null = unknown);
    // GoldMissing = warehouse objects NOT found (null = unknown); NotebookKey/Found drive the vs-dev badge.
    private sealed record StageCheck(
        StageTarget Stage, HashSet<string>? Bronze, HashSet<string>? Silver, HashSet<string>? GoldMissing,
        string? NotebookKey, bool NotebookExists, bool IsDev);

    // LH-bronze · LH-silver (lakehouse, by sanitized name) · Gold (warehouse, by dbo.<rawName>) for one table in one stage.
    private static void AppendStageLayers(TextBlock line, StageCheck sc, string lakehouseName, string rawName)
    {
        AppendLayerBadge(line, "LH-bronze", sc.Bronze is null ? (bool?)null : sc.Bronze.Contains(lakehouseName));
        line.Inlines.Add(new Run("  ·  "));
        AppendLayerBadge(line, "LH-silver", sc.Silver is null ? (bool?)null : sc.Silver.Contains(lakehouseName));
        line.Inlines.Add(new Run("  ·  "));
        AppendLayerBadge(line, "Gold", sc.GoldMissing is null ? (bool?)null : !sc.GoldMissing.Contains("dbo." + rawName));
    }

    // "notebook: baseline / = dev / differs / present / missing / ?" for THIS table in one stage. On "differs" it also adds a
    // clickable "view diff" that opens the diff window with Dev's code on the LEFT and this stage's on the RIGHT.
    private void AppendNotebookBadge(TextBlock line, StageCheck sc, string? devKey)
    {
        if (sc.IsDev)
        {
            AddBadgeRun(line, sc.NotebookExists ? "notebook: present (dev baseline)" : "notebook: missing", sc.NotebookExists ? Brushes.Gray : Brushes.DarkOrange);
            return;
        }
        if (!DeployEditorControl.FabricPrimed || string.IsNullOrWhiteSpace(sc.Stage.WorkspaceId)) { AddBadgeRun(line, "notebook: ?", Brushes.Gray); return; }
        if (!sc.NotebookExists) { AddBadgeRun(line, "notebook: missing", Brushes.DarkOrange); return; }
        if (sc.NotebookKey is null || devKey is null) { AddBadgeRun(line, "notebook: present · code not compared", Brushes.Gray); return; }
        if (string.Equals(sc.NotebookKey, devKey, StringComparison.Ordinal)) { AddBadgeRun(line, "notebook: present · no code diff", Brushes.ForestGreen); return; }

        // Differs — add a "view diff" hyperlink (Dev on the left, this stage on the right).
        AddBadgeRun(line, "notebook: present · differs", Brushes.DarkOrange);
        line.Inlines.Add(new Run("  "));
        var stageName = sc.Stage.StageName ?? sc.Stage.StageCode ?? "stage";
        string devSrc = devKey, stageSrc = sc.NotebookKey;
        var link = new Hyperlink(new Run("view diff"));
        link.Click += (_, _) => DiffDialog.ShowCompare(this, $"Notebook — Dev vs {stageName}", $"Left = Dev    •    Right = {stageName}", devSrc, stageSrc);
        line.Inlines.Add(link);
    }

    private static void AddBadgeRun(TextBlock line, string text, Brush brush)
        => line.Inlines.Add(new Run(text) { Foreground = brush, FontWeight = FontWeights.SemiBold });

    // Appends a "label ✓/✗/?" badge Run: green = deployed, orange = not, gray = unknown (layer not reachable / not configured).
    private static void AppendLayerBadge(TextBlock line, string label, bool? state)
    {
        var glyph = state is null ? "?" : state.Value ? "✓" : "✗";
        var brush = state is null ? Brushes.Gray : state.Value ? Brushes.ForestGreen : Brushes.DarkOrange;
        line.Inlines.Add(new Run($"{label} {glyph}") { Foreground = brush, FontWeight = FontWeights.SemiBold });
    }

    // OBJECT_ID existence for a set of names on one connection → the subset that's MISSING; null when the connection can't be
    // reached (so callers render "?" rather than a false "deployed/not-deployed").
    private static async Task<HashSet<string>?> SafeMissingObjectsAsync(PipelineRepository repo, IEnumerable<string> names, List<string>? diagnostics = null, string label = "SQL")
    {
        try { return new HashSet<string>(await repo.GetMissingObjectsAsync(names), StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) { diagnostics?.Add($"{label}: {ex.Message}"); return null; }
    }

    // The set of table names in one DEV-lakehouse schema via the OneLake table API; null when Fabric/OneLake can't be reached
    // (the first call may prompt a one-time Azure Storage consent) → callers render "?" rather than a false "deployed".
    private static async Task<HashSet<string>?> SafeLakehouseTablesAsync(string workspaceId, string lakehouseId, string schema, List<string>? diagnostics = null, CancellationToken ct = default)
    {
        try { return new HashSet<string>(await DeployEditorControl.SharedFabric().ListLakehouseTableNamesAsync(workspaceId, lakehouseId, schema, ct), StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) { diagnostics?.Add($"Lakehouse {schema}: {ex.Message}"); return null; }
    }

    // Removes ONLY the control-table membership row — the deployed notebook / tables / SQL are left in place (the tool can't
    // clean those up safely). Re-adding the table later lets Generate's existence check + the repo tell you what's there.
    private async Task RemoveTableAsync(PipelineTableLakehouse row)
    {
        if (MessageBox.Show(this,
                $"Remove table \"{row.BronzeTableName}\" from \"{row.PipelineName}\"?\n\n"
                + "This removes ONLY the control-table entry — the table stops being processed. The DEPLOYED items are LEFT in "
                + "place: the Fabric notebook, the lakehouse tables/data, and the DMS02 + warehouse SQL. If you re-add the table "
                + "later, Generate detects the existing items (✓ exists) and the repo still holds the code.",
                "Remove table", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }
        try
        {
            if (row.PipelineTableId != 0)
            {
                await _repo.DeleteTableLakehouseAsync(row.PipelineTableId);
            }
            ShowPlaceholder("Table removed", $"\"{row.BronzeTableName}\" was removed from \"{row.PipelineName}\" (deployed items left in place).");
            await BuildTreeAsync();
            StatusText.Text = $"Removed {row.BronzeTableName} from {row.PipelineName}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Remove failed: " + ex.Message;
        }
    }

    // Standalone lock/unlock for the table's notebook — immediate control-table write (no Publish/regenerate). Locking asks
    // for the reason; the Publish gate reads this flag and leaves a locked notebook alone (SQL still deploys).
    private async Task ToggleLockAsync(ShellNode node)
    {
        var row = node.TableRow;
        if (row is null)
        {
            return;
        }
        try
        {
            if (row.ManuallyEdited)
            {
                if (MessageBox.Show(this,
                        $"Unlock \"{row.BronzeTableName}\"?\n\nThe generator will be allowed to regenerate and overwrite its notebook again."
                        + (string.IsNullOrWhiteSpace(row.ManualEditNote) ? "" : $"\n\nCurrent lock reason:\n{row.ManualEditNote}"),
                        "Unlock table", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }
                await _repo.SetManualEditLockAsync(row.BronzeTableName, false, row.ManualEditNote);
                row.ManuallyEdited = false;
                StatusText.Text = $"Unlocked {row.BronzeTableName}.";
            }
            else
            {
                var prompt = new TextInputWindow(
                    "Lock table",
                    $"Why is \"{row.BronzeTableName}\" being hand-managed? Locking its notebook stops Publish from overwriting your manual edits.",
                    row.ManualEditNote) { Owner = this };
                if (prompt.ShowDialog() != true)
                {
                    return;
                }
                var note = string.IsNullOrWhiteSpace(prompt.ResponseText) ? null : prompt.ResponseText;
                await _repo.SetManualEditLockAsync(row.BronzeTableName, true, note);
                row.ManuallyEdited = true;
                row.ManualEditNote = note;
                StatusText.Text = $"Locked {row.BronzeTableName} — Publish won't overwrite its notebook.";
            }
            node.Title = row.ManuallyEdited ? "🔒 " + row.BronzeTableName : row.BronzeTableName;   // reflect the lock icon in the tree
            ShowTable(node);   // re-render the panel with the new lock state
        }
        catch (Exception ex)
        {
            StatusText.Text = "Lock/unlock failed: " + ex.Message;
        }
    }

    // Resolves this table's notebook GUID for EVERY stage BY NAME: signs in to Fabric (interactive, silent after the first
    // prompt via the persisted token cache), looks up nb_<table>_Lakehouse in each stage's workspace (_Stage.WorkspaceId), and
    // writes the found GUID to _ExcedeETLTableStage.NotebookId. That's what lets the ONE promoted pipeline run each stage's own
    // notebook without anyone copy-pasting a GUID. Skips stages with no workspace id or no matching notebook (reported inline).
    private async Task ResolveNotebookGuidsAsync(PipelineTableLakehouse row)
    {
        var table = row.BronzeTableName;
        StatusText.Text = $"Resolving notebook GUIDs for {table}…";
        try
        {
            var notebookName = LakehouseSparkGen.NotebookName(table);
            var stages = await _repo.GetStageTargetsAsync();
            var fabric = new FabricNotebookClient(AppSettings.Current.FabricClientId, AppSettings.Current.FabricTenantId);
            await fabric.PrimeAsync();

            var results = "";
            foreach (var s in stages)
            {
                string outcome;
                if (string.IsNullOrWhiteSpace(s.WorkspaceId))
                {
                    outcome = "no workspace id";
                }
                else
                {
                    var id = await fabric.FindNotebookIdByNameAsync(s.WorkspaceId, notebookName);
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        outcome = "not found";
                    }
                    else
                    {
                        await _repo.SetStageNotebookIdAsync(table, s.StageCode, id);
                        outcome = "✓";
                    }
                }
                results += (results.Length > 0 ? ", " : "") + $"{s.StageCode} {outcome}";
            }
            StatusText.Text = $"{table} notebook GUIDs — {results}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Resolve notebook GUIDs failed: " + ex.Message;
        }
    }

    // Fills the stage picker from the _Stage targets (same rows the CI-CD tab edits). Leaves the button disabled if the
    // targets can't be read yet (e.g. the _Stage ALTER hasn't been applied).
    private async Task LoadStageComboAsync(ComboBox combo, Button deployButton, bool enableButton = true)
    {
        try
        {
            var stages = await _repo.GetStageTargetsAsync();
            combo.ItemsSource = stages;
            if (stages.Count > 0)
            {
                combo.SelectedIndex = 0;
                deployButton.IsEnabled = enableButton;
            }
        }
        catch
        {
            // _Stage targets not available yet — leave the combo empty / button disabled.
        }
    }

    // Generates this table's warehouse DDL (the SAME GenerationService the Deploy node uses) and applies it to the chosen
    // stage's warehouse — the Dev apply path, just with the connection's Data Source swapped to that stage's endpoint (catalog
    // + auth stay). DROP+CREATE, so it warns first. The warehouse ITEM must already exist in the stage (deployment pipeline).
    private async Task DeployWarehouseToStageAsync(string table, StageTarget stage)
    {
        if (string.IsNullOrWhiteSpace(stage.WarehouseEndpoint))
        {
            StatusText.Text = $"{stage.StageName}: no Warehouse Endpoint set (Settings ▸ CI-CD).";
            return;
        }
        if (string.IsNullOrWhiteSpace(AppSettings.Current.GoldWarehouseConnectionString))
        {
            StatusText.Text = "Set the Gold Warehouse connection (Settings ▸ Fabric) first.";
            return;
        }
        if (MessageBox.Show(this,
                $"Apply the generated WAREHOUSE DDL for \"{table}\" to the {stage.StageName} warehouse?\n\n"
                + $"Workspace: {stage.WorkspaceName}\n\n"
                + "This runs DROP + CREATE for the staging table, the gold table, and the MergeWH proc — the tables are "
                + "RECREATED and their data is lost. The warehouse item must already exist in that stage (created by the Fabric "
                + "deployment pipeline).",
                "Deploy warehouse DDL", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        StatusText.Text = $"Deploying {table} warehouse DDL to {stage.StageName}…";
        try
        {
            var bronzeDatabase = string.IsNullOrWhiteSpace(AppSettings.Current.ConnectionString)
                ? "" : new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.ConnectionString).InitialCatalog;
            var gen = new GenerationService(_repo, _excedeDatabase, bronzeDatabase, _schemaStudio);
            var result = await gen.GenerateAsync(table);

            // Dev's resolved gold connection (right catalog + auth), pointed at THIS stage's warehouse endpoint.
            var stageConn = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.GoldWarehouseConnectionResolved)
            {
                DataSource = stage.WarehouseEndpoint
            }.ConnectionString;

            var warehouse = new PipelineRepository(stageConn);
            foreach (var artifact in result.Warehouse)
            {
                await warehouse.ExecuteBatchesAsync(artifact.Batches);
            }
            StatusText.Text = $"{table}: warehouse DDL applied to {stage.StageName} ({result.Warehouse.Count} objects).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Deploy to {stage.StageName} failed: " + ex.Message;
        }
    }

    private async Task ShowColumnsAsync(string table)
    {
        var editor = new ColumnEditorControl();
        editor.Configure(_repo, _excedeDatabase, _schemaStudio);
        await HostLockableEditorAsync(table, editor);   // read-only + banner when the table is locked
        await editor.LoadAsync(table);
    }

    private async Task ShowStagesAsync(string table)
    {
        var editor = new StageEditorControl();
        editor.Configure(_repo);
        DetailHost.Child = editor;
        await editor.LoadAsync(table);
    }

    private async Task ShowParentDateAsync(string table)
    {
        var editor = new ParentDateEditorControl();
        editor.Configure(_repo, _excedeDatabase);
        await HostLockableEditorAsync(table, editor);   // read-only + banner when the table is locked
        await editor.LoadAsync(table);
    }

    // When a table is LOCKED (Deployed / hand-managed), its GENERATION-INPUT editors (Columns, Date window, Clustering) are
    // shown read-only with a banner — changing them is pointless while regeneration is blocked. Load config is deliberately
    // NOT routed through here (it's the per-stage run window, legitimately changed after deploy). Unlock to edit.
    private async Task HostLockableEditorAsync(string table, UserControl editor)
    {
        if (!await IsTableLockedAsync(table))
        {
            DetailHost.Child = editor;
            return;
        }
        editor.IsEnabled = false;
        var banner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFD, 0xF2, 0xE0)),
            BorderBrush = Brushes.DarkOrange, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6, 10, 6)
        };
        banner.Child = new TextBlock
        {
            Text = "🔒 Deployed — read-only. Unlock this table from its table view to change these generation inputs.",
            Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap
        };
        var dock = new DockPanel();
        DockPanel.SetDock(banner, Dock.Top);
        dock.Children.Add(banner);
        dock.Children.Add(editor);
        DetailHost.Child = dock;
    }

    private async Task<bool> IsTableLockedAsync(string table) =>
        (await _repo.GetTablesLakehouseAsync())
            .Any(t => string.Equals(t.BronzeTableName, table, StringComparison.OrdinalIgnoreCase) && t.ManuallyEdited);

    private async Task ShowDeployAsync(string table)
    {
        var editor = new DeployEditorControl();
        editor.Configure(_repo);
        DetailHost.Child = editor;
        await editor.LoadAsync(table);
    }

    private async Task ShowReleaseAsync(string table)
    {
        var editor = new ReleaseEditorControl();
        DetailHost.Child = editor;
        await editor.LoadAsync(table);
    }

    // Creates a new lakehouse pipeline from scratch (dbo._Pipeline_Lakehouse) via the classic PipelineEditWindow dialog, then
    // rebuilds the tree and selects the new pipeline in the "add a table" combo. No Fabric calls — a pipeline is just a
    // control-table header until tables are added and generated.
    private async void NewPipeline_Click(object sender, RoutedEventArgs e)
    {
        var pipeline = new Pipeline { PipelineName = "New Pipeline", Enabled = true };
        if (new PipelineEditWindow(pipeline) { Owner = this }.ShowDialog() != true)
        {
            return;
        }
        try
        {
            var existing = await _repo.GetPipelinesLakehouseAsync();
            if (existing.Any(p => string.Equals(p.PipelineName, pipeline.PipelineName, StringComparison.OrdinalIgnoreCase)))
            {
                StatusText.Text = $"A pipeline named \"{pipeline.PipelineName}\" already exists — not added.";
                return;
            }
            await _repo.SavePipelineLakehouseAsync(pipeline);
            await BuildTreeAsync();
            StatusText.Text = $"Created pipeline \"{pipeline.PipelineName}\". Right-click it to add tables.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Create pipeline failed: " + ex.Message;
        }
    }

    // ---- Pipeline right-click menu (Add table / Edit / Delete) ----

    private ShellNode? _ctxPipeline;   // the pipeline node that was right-clicked; the menu acts on THIS, not the selection.

    // Right-click remembers (and selects) the pipeline node under the cursor; a non-pipeline clears it so the menu is suppressed.
    private void Nav_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        var node = item?.DataContext as ShellNode;
        _ctxPipeline = node is { Kind: ShellNodeKind.Pipeline } ? node : null;
        if (_ctxPipeline is not null && item is not null) item.IsSelected = true;
    }

    private void Nav_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_ctxPipeline is null) e.Handled = true;   // right-clicked something that isn't a pipeline → no menu
    }

    // Add a table to the right-clicked pipeline via the wizard (pipeline pre-selected). On finish, rebuild + open the Deploy node.
    private async void CtxAddTable_Click(object sender, RoutedEventArgs e)
    {
        if (_ctxPipeline?.Pipeline is not Pipeline pipeline) return;
        var pipelines = (Nav.ItemsSource as IEnumerable<ShellNode> ?? Enumerable.Empty<ShellNode>())
            .Where(n => n.Kind == ShellNodeKind.Pipeline && n.Pipeline is not null)
            .Select(n => n.Pipeline!)
            .ToList();
        var wizard = new AddTableWizard(_repo, _excedeDatabase, pipelines, pipeline) { Owner = this };
        var ok = wizard.ShowDialog();
        await BuildTreeAsync();   // refresh even on Cancel — the wizard creates the row at step 1, so it may exist either way
        if (!string.IsNullOrWhiteSpace(wizard.AddedTableName))
        {
            StatusText.Text = $"Added {wizard.AddedTableName}.";
            if (ok == true) await ShowDeployAsync(wizard.AddedTableName!);
        }
    }

    private async void CtxEditPipeline_Click(object sender, RoutedEventArgs e)
    {
        if (_ctxPipeline?.Pipeline is Pipeline pipeline) await EditPipelineAsync(pipeline);
    }

    private async void CtxDeletePipeline_Click(object sender, RoutedEventArgs e)
    {
        if (_ctxPipeline?.Pipeline is Pipeline pipeline) await DeletePipelineAsync(pipeline);
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null && d is not T) d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        return d as T;
    }

    // System menu — open the reverse "tables by pipeline" view, Settings, or the classic window (kept compiling for the
    // full generate workflow + pipeline/column-rule management not yet migrated into the shell).
    private void OpenTablesByPipeline_Click(object sender, RoutedEventArgs e) =>
        new TablesByPipelineWindow { Owner = this }.Show();

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        new SettingsWindow { Owner = this }.ShowDialog();

    // Help: System ▸ Help… opens the index at the overview; the per-screen "?" opens the current node's section.
    private void OpenHelp_Click(object sender, RoutedEventArgs e) =>
        new HelpWindow { Owner = this }.Show();

    private void HelpContext_Click(object sender, RoutedEventArgs e) =>
        new HelpWindow(HelpKeyFor(_currentNode)) { Owner = this }.Show();

    private static string HelpKeyFor(ShellNode? node) => node?.Kind switch
    {
        ShellNodeKind.Pipeline => "pipelines",
        ShellNodeKind.Table => "tables",
        ShellNodeKind.Columns => "columns",
        ShellNodeKind.LoadConfig or ShellNodeKind.Stage => "loadconfig",
        ShellNodeKind.ParentDate or ShellNodeKind.Clustering => "datewindow",
        ShellNodeKind.Deploy => "deploy",
        ShellNodeKind.Release => "release",
        _ => "overview"
    };
}
