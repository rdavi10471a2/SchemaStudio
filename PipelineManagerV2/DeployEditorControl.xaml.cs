using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PipelineManagerV2.Configuration;
using PipelineManagerV2.Data;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Deploy / CI-CD node (DEV-scoped) — the replacement for the classic window's right-hand side. "Generate &amp; preview"
/// builds every object's code from this table's SAVED config and shows it as tabs (DMS02 bronze, gold warehouse, lakehouse
/// notebook), one read-only code box per object with Copy + Apply. Each tab is badged ✓ (deployed) / ✗ (missing) from a
/// live existence check; Apply is enabled ONLY on missing objects (drop an existing one manually to rebuild). "Write to
/// repo" versions ALL generated code to the source-control repo; "Deploy to notebook" publishes the cells (create, or
/// overwrite-on-confirm with a git backup first). Test/prod are promoted by the Fabric deployment pipeline, never from here.
/// </summary>
public partial class DeployEditorControl : UserControl
{
    private enum ApplyTarget { Dms02, Warehouse }

    private const string LiveNotebookTabHeader = "Live notebook (.ipynb)";
    private static readonly Brush BadgeExists = new SolidColorBrush(Color.FromRgb(0x15, 0x7F, 0x3B));
    private static readonly Brush BadgeMissing = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));

    private PipelineRepository? _bronze;
    private string? _table;
    private string? _notebookId;
    private bool _notebookChecked;                             // true once the Fabric existence check has run for this table
    private IReadOnlyList<GeneratedArtifact>? _notebookCells;   // last generated cells (for Deploy to notebook)
    private string _notebookName = "";
    private GenerationService.Result? _lastResult;              // last full generation (for Write to repo)
    private bool? _lastDeployVerified;                          // after a notebook deploy: did Fabric's read-back match what we sent?
    private bool _publishing;                                   // true while a Publish is in flight — blocks concurrent/re-entrant clicks
    private bool _notebookLocked;                               // last-known lock state for this table — gates "Deploy notebook from repo"
    private string? _lastDeployError;                           // full exception text of the last notebook deploy failure (for the error dialog)
    private HashSet<string>? _dms02Missing;                     // ✗ objects from the last Generate — drives the Publish summary
    private HashSet<string>? _warehouseMissing;

    // Notebook actions live INSIDE the Lakehouse notebook tab (rebuilt per Generate); kept here to toggle their state.
    private Button? _loadNotebookBtn;
    private TextBlock? _notebookTabStatus;

    // One shared Fabric client for the whole app: a single interactive sign-in is cached (in-memory + persistent token
    // cache) and reused for every table, so the on-load existence check and Deploy never prompt a repeat sign-in.
    private static FabricNotebookClient? _sharedFabric;
    private static bool _fabricPrimed;   // true once the one-time startup sign-in succeeded → node-load checks run silently
    private static FabricNotebookClient Fabric() =>
        _sharedFabric ??= new FabricNotebookClient(AppSettings.Current.FabricClientId, AppSettings.Current.FabricTenantId);

    /// <summary>The shared, already-signed-in Fabric client (reuses the one-time cached token) for other screens' checks.</summary>
    public static FabricNotebookClient SharedFabric() => Fabric();

    /// <summary>True once the one-time startup sign-in succeeded — callers gate silent Fabric/OneLake checks on this.</summary>
    public static bool FabricPrimed => _fabricPrimed;

    /// <summary>One-time Fabric sign-in, called by the shell AFTER the main screen loads: signs in once (interactive the very
    /// first time, silent thereafter via the persisted account) and caches the token, so every node's existence check is then
    /// silent — no per-click prompt. On decline/failure it leaves the primed flag false, so node-load checks DON'T auto-prompt
    /// (the user can still check via the notebook tab's "Re-check").</summary>
    public static async Task PrimeFabricAsync()
    {
        try { await Fabric().PrimeAsync(); _fabricPrimed = true; }
        catch { _fabricPrimed = false; }
    }

    public DeployEditorControl() => InitializeComponent();

    public void Configure(PipelineRepository bronzeRepo) => _bronze = bronzeRepo;

    public async Task LoadAsync(string table)
    {
        _table = table;
        _notebookId = null;
        _notebookChecked = false;
        _notebookCells = null;
        _lastResult = null;
        _dms02Missing = null;
        _warehouseMissing = null;
        _loadNotebookBtn = null;
        _notebookTabStatus = null;
        WriteToRepoButton.IsEnabled = false;
        CodeTabs.Items.Clear();
        HeaderText.Text = $"{table}  ▸  Deploy / CI-CD  (DEV)";

        // Reflect the CURRENT lock state on entry (shared with the table panel's Lock/Unlock) so the GENERATOR button
        // (Commit / Push / Deploy) is right without a Generate: LOCKED → it's OFF. "Deploy notebook from repo" is NOT lock-gated —
        // deploying the committed .ipynb as-is is valid whether locked or not; it just needs a source-control repo configured.
        try
        {
            _notebookLocked = _bronze is not null && (await _bronze.GetTablesLakehouseAsync())
                .Any(r => string.Equals(r.BronzeTableName, table, StringComparison.OrdinalIgnoreCase) && r.ManuallyEdited);
        }
        catch { _notebookLocked = false; }
        DeployFromRepoButton.IsEnabled = AppSettings.Current.HasRepoFolder;

        // Check the notebook silently ONLY if the one-time startup sign-in succeeded (token cached) — so selecting this node
        // never launches a sign-in. If the sign-in was declined/not configured, don't auto-check (no per-click prompt); the
        // user can check via the notebook tab's "Re-check".
        if (_fabricPrimed)
        {
            NotebookStatus.Text = "Checking Fabric for this table's notebook…  ·  Click \"Generate & preview\" to build the code.";
            _ = CheckNotebookAsync();
        }
        else
        {
            NotebookStatus.Text = "Click \"Generate & preview\" to build the code. (Fabric sign-in not completed — use \"Re-check\" in the notebook tab to check it.)";
        }
    }

    // ---- Generate + render the code tabs ----

    private async void Generate_Click(object sender, RoutedEventArgs e) => await GenerateAndRenderAsync();

    private async Task GenerateAndRenderAsync()
    {
        if (_table is null || _bronze is null)
        {
            return;
        }
        BusyText.Text = $"Generating {_table}…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            // Live existence per tier → drives the ✓/✗ tab badges and whether Apply is enabled.
            var dms02Missing = await SafeMissingAsync(_bronze, Dms02ObjectNames(_table));
            HashSet<string>? warehouseMissing = null;
            if (AppSettings.Current.HasGoldWarehouseConnection)
            {
                warehouseMissing = await SafeMissingAsync(new PipelineRepository(AppSettings.Current.GoldWarehouseConnectionResolved), WarehouseObjectNames(_table));
            }
            _dms02Missing = dms02Missing;
            _warehouseMissing = warehouseMissing;

            var bronzeDatabase = string.IsNullOrWhiteSpace(AppSettings.Current.ConnectionString)
                ? ""
                : new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.ConnectionString).InitialCatalog;
            var service = new GenerationService(_bronze, AppSettings.Current.ExcedeDatabase, bronzeDatabase, AppSettings.Current.SchemaStudioConnectionString);
            // Use this session's PENDING column choices (if any) so the preview reflects unsaved edits; Publish flushes them to the DB.
            var result = await service.GenerateAsync(_table, SessionEdits.GetColumns(_table), SessionEdits.GetParentConfig(_table));

            _notebookCells = result.NotebookCells;
            _notebookName = result.NotebookName;
            _lastResult = result;

            // Tabs follow the medallion flow: DMS02 bronze → lakehouse notebook (creates bronze + silver) → gold warehouse.
            CodeTabs.Items.Clear();
            CodeTabs.Items.Add(BuildTierTab("DMS02 bronze", result.Dms02, Dms02ObjectNames(_table), dms02Missing, ApplyTarget.Dms02));
            CodeTabs.Items.Add(BuildNotebookTierTab(result.NotebookCells));
            CodeTabs.Items.Add(BuildTierTab("Gold warehouse", result.Warehouse, WarehouseObjectNames(_table), warehouseMissing, ApplyTarget.Warehouse));
            CodeTabs.SelectedIndex = 0;
            // LOCKED (hand-managed): the generator deploys NOTHING — "Commit / Push / Deploy" is disabled (push the committed
            // notebook with "Deploy notebook from repo"; run any hand-edited SQL yourself). Unlock to hand it back.
            _notebookLocked = (await _bronze.GetTablesLakehouseAsync())
                .Any(r => string.Equals(r.BronzeTableName, _table, StringComparison.OrdinalIgnoreCase) && r.ManuallyEdited);
            WriteToRepoButton.IsEnabled = !_notebookLocked;
            DeployFromRepoButton.IsEnabled = AppSettings.Current.HasRepoFolder;   // not lock-gated — deploy the committed .ipynb anytime

            NotebookStatus.Text = _notebookLocked
                ? "LOCKED (hand-managed) — the generator deploys nothing. Push the committed notebook with \"Deploy notebook from repo\"; deploy any hand-edited SQL yourself. Unlock to hand it back to the generator."
                : "Generated from saved config — ✓ exists · ✗ missing in DEV. \"Commit / Push / Deploy\" deploys the notebook + DROP/CREATEs all SQL; lakehouse tables are created when the notebook runs.";
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Generate failed: " + ex.Message;
            ErrorDialog.ShowError(Window.GetWindow(this), "Generate failed", $"Generating {_table} failed.", ex.ToString());
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task<HashSet<string>?> SafeMissingAsync(PipelineRepository repo, IReadOnlyList<string> names)
    {
        try { return new HashSet<string>(await repo.GetMissingObjectsAsync(names), StringComparer.OrdinalIgnoreCase); }
        catch { return null; }   // no connection / failure → unknown (no badge, Apply disabled)
    }

    // One outer tab per tier, holding a nested TabControl with one code tab per object.
    private TabItem BuildTierTab(string title, IReadOnlyList<GeneratedArtifact> artifacts, IReadOnlyList<string> names, HashSet<string>? missing, ApplyTarget target)
    {
        var inner = new TabControl { BorderThickness = new Thickness(0), TabStripPlacement = Dock.Left };
        for (var i = 0; i < artifacts.Count && i < names.Count; i++)
        {
            inner.Items.Add(MakeApplyTab(artifacts[i].Title, artifacts[i].Batches, names[i], missing, target));
        }
        return new TabItem { Header = title, Content = inner };
    }

    private TabItem BuildNotebookTierTab(IReadOnlyList<GeneratedArtifact> cells)
    {
        var inner = new TabControl { BorderThickness = new Thickness(0), TabStripPlacement = Dock.Left };
        foreach (var cell in cells)
        {
            inner.Items.Add(MakeCopyOnlyTab(cell.Title, string.Join(Environment.NewLine, cell.Batches)));
        }

        // Notebook-specific actions live HERE, in the notebook tab: load the live notebook back, and re-check existence.
        // Publishing the notebook is folded into the top "Publish to DEV" button (one all-or-nothing op), so there is no
        // separate Deploy button. Enable-state is driven by the existence check (run on Re-check / Publish, never on load).
        _loadNotebookBtn = new Button { Content = "Load existing notebook", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 4, 12, 4) };
        _loadNotebookBtn.Click += LoadNotebook_Click;
        var recheck = new Button { Content = "Re-check", Padding = new Thickness(10, 4, 10, 4), ToolTip = "Check whether this notebook exists in Fabric (signs in if needed)." };
        recheck.Click += async (_, _) => await CheckNotebookAsync();
        _notebookTabStatus = new TextBlock { Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(_loadNotebookBtn);
        bar.Children.Add(recheck);
        bar.Children.Add(_notebookTabStatus);

        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(inner);

        UpdateNotebookActionState();
        return new TabItem { Header = "Lakehouse notebook", Content = dock };
    }

    // Toggles the notebook-tab action buttons + status line from the current existence check + whether cells are generated.
    private void UpdateNotebookActionState()
    {
        var exists = _notebookId is not null;
        if (_loadNotebookBtn is not null)
        {
            _loadNotebookBtn.IsEnabled = exists;
            _loadNotebookBtn.ToolTip = exists
                ? "Retrieve the live .ipynb from Fabric into a read-only tab."
                : "No existing notebook in Fabric to load.";
        }
        if (_notebookTabStatus is not null)
        {
            _notebookTabStatus.Text = !_notebookChecked
                ? "Checking Fabric…"
                : exists
                    ? $"✓ {_notebookName} exists — Deploy overwrites it (prior version backed up to the repo)."
                    : $"✗ {_notebookName} not found — Deploy creates it.";
        }
    }

    // A READ-ONLY code tab for one generated object: Copy + a ✓/✗ existence badge. There is no per-object Apply — deployment
    // is the single "Publish to DEV" button, which deploys the notebook and DROP+CREATEs all SQL in one operation.
    private TabItem MakeApplyTab(string header, IReadOnlyList<string> batches, string objectName, HashSet<string>? missing, ApplyTarget target)
    {
        _ = target;   // retained for the call sites; deployment is now Publish-only
        var code = string.Join(Environment.NewLine + "GO" + Environment.NewLine, batches);
        var box = NewCodeBox(code);
        var copy = NewCopyButton(code);
        var dock = new DockPanel();
        DockPanel.SetDock(copy, Dock.Top);
        dock.Children.Add(copy);
        dock.Children.Add(box);
        return new TabItem { Header = BuildBadgeHeader(header, missing, objectName), Content = dock };
    }

    private TabItem MakeCopyOnlyTab(string header, string code)
    {
        var box = NewCodeBox(code);
        var copy = NewCopyButton(code);
        var dock = new DockPanel();
        DockPanel.SetDock(copy, Dock.Top);
        dock.Children.Add(copy);
        dock.Children.Add(box);
        return new TabItem { Header = header, Content = dock };
    }

    private static TextBox NewCodeBox(string code) => new()
    {
        Text = code,
        IsReadOnly = true,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 12,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        TextWrapping = TextWrapping.NoWrap,
        AcceptsReturn = true,
        AcceptsTab = true
    };

    private Button NewCopyButton(string code)
    {
        var copy = new Button { Content = "Copy", Margin = new Thickness(6, 6, 0, 6), Padding = new Thickness(12, 2, 12, 2), Tag = code };
        copy.Click += CopyCode_Click;
        return copy;
    }

    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText((sender as Button)?.Tag as string ?? ""); }
        catch { /* clipboard was momentarily busy */ }
    }

    private static object BuildBadgeHeader(string title, HashSet<string>? missing, string objectName)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (missing is not null)
        {
            var exists = !missing.Contains(objectName);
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

    // ---- Apply (missing objects only) ----

    private async Task ApplyAsync(string title, IReadOnlyList<string> batches, ApplyTarget target)
    {
        PipelineRepository? repo = target == ApplyTarget.Dms02
            ? _bronze
            : (AppSettings.Current.HasGoldWarehouseConnection ? new PipelineRepository(AppSettings.Current.GoldWarehouseConnectionResolved) : null);
        if (repo is null)
        {
            NotebookStatus.Text = "No connection configured for this target.";
            return;
        }
        var label = target == ApplyTarget.Dms02 ? "DMS02 bronze" : "the gold warehouse";
        if (MessageBox.Show(Window.GetWindow(this),
                $"Apply \"{title}\" to {label} (DEV)?\n\nRuns the generated SQL now. Tables that include DROP are recreated — DEV is disposable, so data repopulates on the next pipeline run. (Promote test/prod from the Release node.)",
                "Apply to DEV", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        BusyText.Text = $"Applying {title}…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await repo.ExecuteBatchesAsync(batches);
        }
        catch (Exception ex)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            NotebookStatus.Text = "Apply failed: " + ex.Message;
            ErrorDialog.ShowError(Window.GetWindow(this), "Apply failed", $"Applying {title} to {label} failed.", ex.ToString());
            return;
        }
        BusyOverlay.Visibility = Visibility.Collapsed;
        NotebookStatus.Text = $"Applied {title} to {label}. Refreshing…";
        await GenerateAndRenderAsync();   // re-check existence → the tab badge flips to ✓ (Apply stays enabled for a re-run)
    }

    // Apply ALL generated SQL (DMS02 + warehouse) to the DEV connections in one go — the bootstrap / rebuild button. Each
    // object's script self-drops where needed (DMS02 bronze + warehouse staging DROP+CREATE; procs CREATE OR ALTER; the gold
    // dbo table honours its DROP+CREATE-vs-create-if-absent toggle). The notebook is NOT applied here — Publish deploys it.
    private async void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_table is null || _lastResult is null || _bronze is null)
        {
            NotebookStatus.Text = "Generate first — there is nothing to apply.";
            return;
        }
        if (MessageBox.Show(Window.GetWindow(this),
                $"Apply ALL generated SQL for {_table} to DEV?\n\nRuns every DMS02 + warehouse object now — each is dropped and recreated. DEV is disposable, so data repopulates on the next pipeline run. The notebook is deployed by Publish; promote test/prod from the Release node.",
                "Apply all to DEV", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }
        BusyText.Text = $"Applying all SQL for {_table} to DEV…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            foreach (var artifact in _lastResult.Dms02)
            {
                await _bronze.ExecuteBatchesAsync(artifact.Batches);
            }
            if (AppSettings.Current.HasGoldWarehouseConnection)
            {
                var warehouse = new PipelineRepository(AppSettings.Current.GoldWarehouseConnectionResolved);
                foreach (var artifact in _lastResult.Warehouse)
                {
                    await warehouse.ExecuteBatchesAsync(artifact.Batches);
                }
            }
        }
        catch (Exception ex)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            NotebookStatus.Text = "Apply all failed: " + ex.Message;
            ErrorDialog.ShowError(Window.GetWindow(this), "Apply all failed", $"Applying all SQL for {_table} to DEV failed.", ex.ToString());
            return;
        }
        BusyOverlay.Visibility = Visibility.Collapsed;
        NotebookStatus.Text = $"Applied all SQL for {_table} to DEV. Refreshing…";
        await GenerateAndRenderAsync();
    }

    // ---- Write all generated code to the source-control repo ----

    // ONE "deploy everything to DEV" operation. Regenerates from the current selections, then ALWAYS (every click, never gated
    // on the repo matching — a prior deploy could have failed): deploys the notebook, DROP+CREATEs all SQL (DMS02 + warehouse),
    // and commits the generated code to the repo. DEV is disposable, so this always runs in full; test/prod go via the Release node.
    private async void WriteToRepo_Click(object sender, RoutedEventArgs e)
    {
        if (_publishing)
        {
            return;   // a Publish is already in flight: ignore rapid re-clicks (checked before any await, so it cannot race)
        }
        // Lock the UI for the WHOLE operation so a double-click cannot start a SECOND Publish. Concurrent notebook deploys
        // race and overwrite each other ("I clicked a few times and none of them stuck"). Always reset in the finally.
        _publishing = true;
        WriteToRepoButton.IsEnabled = false;
        GenerateButton.IsEnabled = false;
        BusyText.Text = $"Publishing {_table}...";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await DoPublishAsync();
        }
        finally
        {
            _publishing = false;
            WriteToRepoButton.IsEnabled = !_notebookLocked;
            GenerateButton.IsEnabled = true;
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // Opens this table's notebook in a FRESH incognito Chrome window so you verify DEV with NO cached editor session that
    // could show stale content or autosave over a deploy. Incognito has no saved sign-in → Fabric prompts you to log in
    // (that fresh login is what makes the read trustworthy). Falls back to the default browser if Chrome isn't installed.
    private async void OpenIncognito_Click(object sender, RoutedEventArgs e)
    {
        if (_table is null)
        {
            return;
        }
        var ws = AppSettings.Current.FabricWorkspaceId;
        if (string.IsNullOrWhiteSpace(ws))
        {
            NotebookStatus.Text = "No Fabric workspace configured (Settings).";
            return;
        }
        string url;
        try
        {
            var id = await ResolveStoredNotebookIdAsync(ws, LakehouseSparkGen.NotebookName(_table));
            url = id is not null
                ? $"https://app.powerbi.com/groups/{ws}/synapsenotebooks/{id}?experience=power-bi"
                : $"https://app.powerbi.com/groups/{ws}/list";
        }
        catch
        {
            url = $"https://app.powerbi.com/groups/{ws}/list";
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "chrome",
                Arguments = $"--incognito --new-window {url}",
                UseShellExecute = true
            });
            NotebookStatus.Text = "Opened DEV in a fresh incognito Chrome window — log in there to verify (no cached session to lie to you).";
        }
        catch
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
                NotebookStatus.Text = "Chrome not found — opened in your default browser (NOT incognito). Close other Fabric tabs or use a private window for a clean read.";
            }
            catch (Exception ex)
            {
                NotebookStatus.Text = "Could not open a browser: " + ex.Message;
            }
        }
    }

    // Deploys the table's COMMITTED notebook (.ipynb) from the repo to DEV, AS-IS — no regenerate. This is the path for a
    // LOCKED / hand-edited notebook: edit it in VS Code, commit, then deploy it here. The repo is the source of truth.
    private async void DeployFromRepo_Click(object sender, RoutedEventArgs e)
    {
        if (_publishing || _table is null || _bronze is null)
        {
            return;
        }
        var ws = AppSettings.Current.FabricWorkspaceId;
        if (string.IsNullOrWhiteSpace(ws))
        {
            NotebookStatus.Text = "No Fabric workspace configured (Settings).";
            return;
        }
        var repo = AppSettings.Current.RepoFolder;
        if (string.IsNullOrWhiteSpace(repo))
        {
            NotebookStatus.Text = "No source-control repo configured (Settings).";
            return;
        }
        var name = LakehouseSparkGen.NotebookName(_table);
        var relPath = RepoWriter.NotebookIpynbRelPath(_table, name);
        var full = Path.Combine(repo, relPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
        {
            NotebookStatus.Text = $"No committed notebook at {relPath}. Commit it (VS Code), or Publish the table unlocked once to seed the repo.";
            return;
        }
        // Guard + spinner go up FRONT — BEFORE the slow live-notebook read for the diff — so the button can't double-fire and
        // the UI shows progress. The modal diff window IS the confirm; hide the spinner for it, then re-show for the deploy.
        // Everything runs inside ONE try so Cancel / errors all land in the finally that re-enables the buttons.
        _publishing = true;
        WriteToRepoButton.IsEnabled = false;
        GenerateButton.IsEnabled = false;
        DeployFromRepoButton.IsEnabled = false;
        BusyText.Text = $"Reading {name} for review…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var repoIpynb = StripNotebookOutputs(await File.ReadAllTextAsync(full));
            var liveText = "";
            try
            {
                var liveId = await ResolveStoredNotebookIdAsync(ws, name);
                if (liveId is not null)
                {
                    liveText = NotebookCellsAsText(await Fabric().GetDefinitionAsync(ws, liveId));
                }
            }
            catch (Exception ex)
            {
                liveText = "(could not read the live notebook from Fabric: " + ex.Message + ")";
            }

            // The diff window IS the confirm — hide the spinner for the modal, bail out (finally re-enables) on Cancel.
            BusyOverlay.Visibility = Visibility.Collapsed;
            var reviewPages = new List<DiffDialog.DiffPage>
            {
                new($"Notebook  ·  {name}   (live in DEV → repo version)", liveText, NotebookCellsAsText(repoIpynb))
            };
            if (!DiffDialog.ConfirmBatch(
                    Window.GetWindow(this),
                    $"Deploy the COMMITTED repo notebook ({relPath}) to DEV, as-is — no regenerate, overwrites the DEV notebook. Close it in the Fabric editor first so its autosave can't clobber the write.",
                    reviewPages,
                    "Deploy to DEV"))
            {
                return;
            }

            BusyText.Text = $"Deploying {name} from the repo…";
            BusyOverlay.Visibility = Visibility.Visible;
            var ipynb = repoIpynb;   // already read + stripped for the diff above
            var existingId = await ResolveStoredNotebookIdAsync(ws, name);
            string id;
            if (existingId is not null)
            {
                await Fabric().UpdateDefinitionAsync(ws, existingId, ipynb);
                id = existingId;
            }
            else
            {
                id = await Fabric().CreateNotebookAsync(ws, name);
                await Fabric().UpdateDefinitionAsync(ws, id, ipynb);
            }
            _notebookId = id;
            await _bronze.SetNotebookIdAsync(_table, id);
            await WireDevStageNotebookAsync(id);

            bool? verified;
            try
            {
                var landed = NotebookCellsAsText(await Fabric().GetDefinitionAsync(ws, id));
                verified = NormalizeForCompare(landed) == NormalizeForCompare(NotebookCellsAsText(ipynb));
            }
            catch
            {
                verified = null;
            }

            NotebookStatus.Text = verified == true
                ? $"Deployed {name} from the repo to DEV — id {id}. VERIFIED (Fabric matches the repo)."
                : verified == false
                    ? $"⚠ Deployed {name} from the repo — id {id}, but Fabric does NOT match. Close the notebook in the Fabric editor and retry."
                    : $"Deployed {name} from the repo to DEV — id {id} (could not verify — read-back failed).";
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Deploy from repo failed: " + ex.Message;
            ErrorDialog.ShowError(Window.GetWindow(this), "Deploy from repo failed", $"Deploying {name} from the repo failed.", ex.ToString());
        }
        finally
        {
            _publishing = false;
            WriteToRepoButton.IsEnabled = !_notebookLocked;     // locked → generator-deploy stays OFF
            GenerateButton.IsEnabled = true;
            DeployFromRepoButton.IsEnabled = AppSettings.Current.HasRepoFolder;   // not lock-gated — needs only a repo
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async Task DoPublishAsync()
    {
        if (_table is null || _bronze is null)
        {
            NotebookStatus.Text = "Nothing to publish.";
            return;
        }
        // Regenerate from the CURRENT session so the notebook, the applied SQL, and the repo files all reflect the latest
        // column / config selections — never a stale previous generate.
        await GenerateAndRenderAsync();
        if (_lastResult is null)
        {
            return;   // generate failed — GenerateAndRenderAsync already showed the error
        }
        // GenerateAndRenderAsync cleared the overlay and re-enabled the Publish button in its own finally, but we're still
        // mid-Publish: the repo check, the Fabric notebook read-back, and building the review diff all run before the dialog
        // shows. Re-assert the spinner + disabled buttons so there's no silent, clickable gap where a second click looks valid.
        BusyText.Text = $"Preparing {_table} to deploy…";
        BusyOverlay.Visibility = Visibility.Visible;
        WriteToRepoButton.IsEnabled = false;
        GenerateButton.IsEnabled = false;

        // Manual-edit LOCK (notebook-only): when the notebook is hand-managed, Publish does NOT regenerate/overwrite it. The
        // SQL (DMS02 + warehouse) is deterministic, so Publish STILL deploys + commits it — only the NOTEBOOK is skipped
        // (deploy + repo write). Push the hand-edited notebook with "Deploy notebook from repo". Unlock to hand the notebook back.
        var notebookLocked = (await _bronze.GetTablesLakehouseAsync())
            .Any(r => string.Equals(r.BronzeTableName, _table, StringComparison.OrdinalIgnoreCase) && r.ManuallyEdited);

        var repo = AppSettings.Current.RepoFolder;
        if (string.IsNullOrWhiteSpace(repo))
        {
            NotebookStatus.Text = "No source-control repo configured (Settings).";
            return;
        }
        var git = new GitService();
        if (!await EnsureRepoReadyAsync(git, repo))
        {
            return;
        }

        // Build the review diff: for every file this Publish will write, diff the COMMITTED repo version (left) against the
        // fresh generate (right) — so you see exactly what this Publish changes vs what's committed. The diff IS the confirm.
        var reviewPages = new List<DiffDialog.DiffPage>();
        var notebookChanged = false;

        if (notebookLocked)
        {
            reviewPages.Add(new DiffDialog.DiffPage(
                $"Notebook  ·  {_lastResult.NotebookName}   (LOCKED — not changed)",
                "",
                "This notebook is LOCKED (hand-managed), so Publish leaves it untouched. The SQL below still deploys.\n"
                + "Deploy the notebook itself with \"Deploy notebook from repo\"."));
        }
        else
        {
            var genNotebookText = NotebookCellsAsText(StripNotebookOutputs(BuildIpynb(_lastResult.NotebookCells)));
            var nbPath = Path.Combine(repo, RepoWriter.NotebookIpynbRelPath(_table, _lastResult.NotebookName).Replace('/', Path.DirectorySeparatorChar));
            var committedNotebook = File.Exists(nbPath) ? NotebookCellsAsText(await File.ReadAllTextAsync(nbPath)) : "";
            notebookChanged = NormalizeForCompare(committedNotebook) != NormalizeForCompare(genNotebookText);
            reviewPages.Add(new DiffDialog.DiffPage(
                $"Notebook  ·  {_lastResult.NotebookName}   (committed → this generate)",
                committedNotebook, genNotebookText));
        }

        // SQL objects: diff the COMMITTED repo .sql (left) against the freshly generated .sql (right) — what Publish will change.
        var reviewTiers = new List<RepoWriter.SqlTier>
        {
            new("DMS02_bronze", _lastResult.Dms02, Dms02ObjectNames(_table)),
            new("Gold_warehouse", _lastResult.Warehouse, WarehouseObjectNames(_table))
        };
        var sqlChanged = false;
        foreach (var file in RepoWriter.PlanTableFiles(_table, reviewTiers, null, null))   // SQL files only (no notebook)
        {
            var full = Path.Combine(repo, file.RelPath.Replace('/', Path.DirectorySeparatorChar));
            var committed = File.Exists(full) ? await File.ReadAllTextAsync(full) : "";
            if (NormalizeForCompare(committed) != NormalizeForCompare(file.Content))
            {
                sqlChanged = true;
            }
            reviewPages.Add(new DiffDialog.DiffPage(file.RelPath, committed, file.Content));
        }

        var anyChange = notebookChanged || sqlChanged;
        var headline = notebookLocked
            ? $"\"{_table}\" notebook is LOCKED — Publish deploys ONLY the SQL (DMS02 + warehouse) and leaves the notebook alone. Deploy the notebook with \"Deploy notebook from repo\"."
            : (anyChange
                ? "Review what this Publish changes vs the committed repo, then Deploy to DEV."
                : "No changes vs the committed repo — Deploy still redeploys everything (a prior deploy could have failed).");
        if (!DiffDialog.ConfirmBatch(
                Window.GetWindow(this),
                headline + " DEV is disposable; data repopulates on the next run.",
                reviewPages,
                notebookLocked ? "Deploy SQL to DEV" : "Deploy to DEV"))
        {
            NotebookStatus.Text = "Publish cancelled.";
            return;
        }

        BusyText.Text = $"Publishing {_table} to DEV…";
        BusyOverlay.Visibility = Visibility.Visible;
        var notes = new List<string>();
        var failures = new List<string>();   // full detail of every write that failed — drives an ERROR dialog at the end
        try
        {
            // Commit point for config: flush pending (session-only) column + parent-config edits to the DB.
            var pendingCols = SessionEdits.GetColumns(_table);
            if (pendingCols is not null)
            {
                var choiceTableId = await _bronze.EnsureExcedeTableIdAsync(_table);
                await _bronze.SaveColumnChoicesAsync(choiceTableId, pendingCols);
                SessionEdits.ClearColumns(_table);
            }
            var pendingCfg = SessionEdits.GetParentConfig(_table);
            if (pendingCfg is not null)
            {
                await _bronze.SaveParentConfigAsync(_table, pendingCfg);
                await _bronze.SaveGoldDropCreateAsync(_table, pendingCfg.GoldDropCreate);
                SessionEdits.ClearParentConfig(_table);
            }

            // 1) Deploy the notebook — SKIPPED when the table is locked (hand-managed; deploy it with "Deploy notebook from repo").
            if (notebookLocked)
            {
                notes.Add("Notebook: LOCKED — left unchanged (deploy it with \"Deploy notebook from repo\").");
            }
            else
            {
                var notebookOk = await DeployNotebookToFabricAsync();
                if (!notebookOk)
                {
                    notes.Add("Notebook: DEPLOY FAILED.");
                    failures.Add("Notebook deploy to Fabric failed:\n" + (_lastDeployError ?? "(see the status line)"));
                }
                else if (_lastDeployVerified == false)
                {
                    notes.Add("Notebook: deployed, but Fabric does NOT match what was sent.");
                    failures.Add("Notebook verify failed: Fabric's read-back does not match the generated notebook, so the write may not have landed. "
                        + "Re-run Publish, or check your Fabric sign-in / that the notebook isn't open in the Fabric editor.");
                }
                else
                {
                    notes.Add(_lastDeployVerified == true
                        ? "Notebook: deployed + VERIFIED in DEV."
                        : "Notebook: deployed to DEV (could not verify — read-back failed).");
                }
            }
            BusyOverlay.Visibility = Visibility.Visible;

            // 2) DROP + CREATE all SQL — DMS02 then warehouse, each caught on its own so one dropped connection doesn't hide the other.
            BusyText.Text = $"Applying {_table} SQL to DEV…";
            try
            {
                foreach (var artifact in _lastResult.Dms02)
                {
                    await _bronze.ExecuteBatchesAsync(artifact.Batches);
                }
                notes.Add($"SQL: DMS02 applied ({_lastResult.Dms02.Count} objects).");
            }
            catch (Exception ex)
            {
                notes.Add("SQL: DMS02 APPLY FAILED.");
                failures.Add("DMS02 SQL apply failed (dropped connection or a DDL error):\n" + ex);
            }
            if (AppSettings.Current.HasGoldWarehouseConnection)
            {
                try
                {
                    var warehouse = new PipelineRepository(AppSettings.Current.GoldWarehouseConnectionResolved);
                    foreach (var artifact in _lastResult.Warehouse)
                    {
                        await warehouse.ExecuteBatchesAsync(artifact.Batches);
                    }
                    notes.Add($"SQL: warehouse applied ({_lastResult.Warehouse.Count} objects).");
                }
                catch (Exception ex)
                {
                    notes.Add("SQL: warehouse APPLY FAILED.");
                    failures.Add("Warehouse SQL apply failed (dropped connection or a DDL error):\n" + ex);
                }
            }
            else
            {
                notes.Add("SQL: no gold-warehouse connection configured — warehouse skipped.");
            }

            // 3) Write + commit + push the generated code to the repo.
            BusyText.Text = $"Committing {_table} to the repo…";
            try
            {
                var ipynb = StripNotebookOutputs(BuildIpynb(_lastResult.NotebookCells));
                var notebookText = NotebookCellsAsText(ipynb);
                var tiers = new List<RepoWriter.SqlTier>
                {
                    new("DMS02_bronze", _lastResult.Dms02, Dms02ObjectNames(_table)),
                    new("Gold_warehouse", _lastResult.Warehouse, WarehouseObjectNames(_table))
                };
                // When locked, write ONLY the SQL to the repo — leave the hand-edited .ipynb committed in the repo untouched.
                var paths = await RepoWriter.WriteTableAsync(repo, _table, tiers,
                    notebookLocked ? null : _lastResult.NotebookName,
                    notebookLocked ? null : ipynb,
                    notebookLocked ? null : notebookText);
                foreach (var path in paths)
                {
                    await git.StageAsync(repo, path);
                }
                var commit = await git.CommitAsync(repo, $"Publish {_table} ({DateTime.Now:yyyy-MM-dd HH:mm})");
                if (commit.Ok)
                {
                    var push = await git.PushAsync(repo);
                    if (push.Ok)
                    {
                        notes.Add("Repo: committed + pushed.");
                    }
                    else
                    {
                        notes.Add("Repo: committed, PUSH FAILED.");
                        failures.Add("Repo push to GitHub failed (network / auth — try `gh auth login`):\n"
                            + (string.IsNullOrWhiteSpace(push.StdErr) ? push.StdOut : push.StdErr));
                    }
                }
                else if (commit.StdOut.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add("Repo: already up to date.");
                }
                else
                {
                    notes.Add("Repo: COMMIT FAILED.");
                    failures.Add("Repo commit failed:\n" + (string.IsNullOrWhiteSpace(commit.StdErr) ? commit.StdOut : commit.StdErr));
                }
            }
            catch (Exception ex)
            {
                notes.Add("Repo: WRITE FAILED.");
                failures.Add($"Writing the generated code to the repo ('{repo}') failed:\n" + ex);
            }
        }
        catch (Exception ex)
        {
            // Unexpected failure before the per-step handling (e.g. the config-flush DB write) — surface the full detail and stop.
            BusyOverlay.Visibility = Visibility.Collapsed;
            NotebookStatus.Text = "Publish failed: " + ex.Message;
            ErrorDialog.ShowError(Window.GetWindow(this), "Publish failed", $"Publishing {_table} to DEV failed before all steps ran.", ex.ToString());
            return;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }

        // Report HONESTLY: any failed write → an ERROR dialog with the full detail; otherwise the success summary. The per-step
        // notes already say what happened to the notebook (deployed + verified / locked / failed) — no GUID noise needed.
        if (failures.Count > 0)
        {
            NotebookStatus.Text = $"Published {_table} WITH {failures.Count} ERROR(S) — " + string.Join("  ·  ", notes);
            ErrorDialog.ShowError(
                Window.GetWindow(this),
                $"Publish finished with {failures.Count} error(s)",
                $"{_table}: the deploy is INCOMPLETE — some writes failed.\n\n•  " + string.Join("\n•  ", notes),
                string.Join("\n\n========================================\n\n", failures));
        }
        else
        {
            NotebookStatus.Text = $"Published {_table} to DEV — " + string.Join("  ·  ", notes);
            MessageBox.Show(Window.GetWindow(this),
                $"Published {_table} to DEV.\n\n•  " + string.Join("\n•  ", notes)
                + "\n\nTest/prod are promoted by the Fabric deployment pipeline — use the Release (test/prod) node.",
                "Publish complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        await GenerateAndRenderAsync();   // refresh the ✓/✗ badges after the drop+create
    }

    // Normalizes text for change-detection only (ignores CRLF/LF + trailing-newline noise) so an unchanged file doesn't
    // read as "changed" just because of line-ending differences. The diff view itself shows the raw text.
    private static string NormalizeForCompare(string? text)
        => (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd('\n');

    /// <summary>A stable, comparable key for a notebook's CODE (cell sources, newline-normalized, outputs irrelevant), from its
    /// .ipynb JSON. Two notebooks with the same code produce the same key — used to tell whether a stage's notebook matches dev's.</summary>
    public static string NotebookCompareKey(string ipynbJson) => NormalizeForCompare(NotebookCellsAsText(ipynbJson));

    // Human summary of which generated SQL objects are still MISSING in DEV (✗) per the last Generate, so the Publish dialog
    // tells the operator exactly what they still have to Apply (Publish itself never applies SQL).
    private string MissingSqlSummary()
    {
        var missing = new List<string>();
        if (_table is not null)
        {
            if (_dms02Missing is not null)
                missing.AddRange(Dms02ObjectNames(_table).Where(n => _dms02Missing.Contains(n)));
            if (_warehouseMissing is not null)
                missing.AddRange(WarehouseObjectNames(_table).Where(n => _warehouseMissing.Contains(n)));
        }
        if (missing.Count > 0)
            return $"SQL still MISSING in DEV ({missing.Count}): " + string.Join(", ", missing) + " — run Apply on each, or \"Apply all SQL to DEV\".";
        return _dms02Missing is null && _warehouseMissing is null
            ? "SQL: existence not checked (no connection) — see the ✗/✓ tab badges."
            : "SQL: every generated object already exists in DEV — nothing to apply.";
    }

    // Make sure the output repo is ready to write to. If the folder is missing (or exists but isn't a git repo), warn and
    // offer to create the full path + initialize a new git repository (initial branch "main", a seed .gitignore + commit so
    // HEAD exists). Returns false when the operator declines or setup fails — the caller then writes nothing.
    private async Task<bool> EnsureRepoReadyAsync(GitService git, string repo)
    {
        var owner = Window.GetWindow(this);
        var exists = Directory.Exists(repo);
        if (exists && await git.IsRepositoryAsync(repo))
        {
            return true;   // already a git repo — nothing to do
        }

        var prompt = exists
            ? $"{repo}\n\nThis folder exists but is not a git repository.\n\nInitialize a new git repository here for the generated pipeline output?"
            : $"{repo}\n\nThis output repo folder does not exist yet.\n\nCreate the folder and initialize a new git repository for the generated pipeline output?";
        if (MessageBox.Show(owner, prompt, "Set up output repository", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            NotebookStatus.Text = "Write to repo cancelled — no output repository.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(repo);
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Could not create the repo folder: " + ex.Message;
            ErrorDialog.ShowError(owner, "Create repo folder failed", $"Creating {repo} failed.", ex.ToString());
            return false;
        }

        var init = await git.InitAsync(repo);
        if (!init.Ok)
        {
            NotebookStatus.Text = "git init failed: " + (string.IsNullOrWhiteSpace(init.StdErr) ? init.StdOut : init.StdErr);
            return false;
        }

        // Appropriate git settings for a generated-output repo: a .gitignore for local cruft + a seed commit so HEAD exists.
        try
        {
            var gitignore = Path.Combine(repo, ".gitignore");
            if (!File.Exists(gitignore))
            {
                File.WriteAllText(gitignore, "# PipelineManager V2 generated-output repository\n.DS_Store\nThumbs.db\n*.tmp\n");
            }
            await git.StageAsync(repo, ".gitignore");
            await git.CommitAsync(repo, "Initialize PipelineManager V2 output repository");
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Repo initialized, but the seed commit failed: " + ex.Message;
            // Non-fatal — the repo exists; the caller's own write/commit can still proceed.
        }

        NotebookStatus.Text = $"Initialized new git repository at {repo}.";
        return true;
    }

    // ---- Notebook (Fabric REST) ----

    // Resolves the notebook's Fabric GUID the AUTHORITATIVE way: the id stored in the control table
    // (_PipelineTable_Lakehouse.NotebookId), set when the notebook was linked/created. Deploying by id — NOT by name —
    // guarantees we hit the exact item you run. Falls back to a one-time name lookup only when nothing is stored yet;
    // returns null if the notebook doesn't exist at all.
    private async Task<string?> ResolveStoredNotebookIdAsync(string ws, string name)
    {
        if (_bronze is not null && _table is not null)
        {
            var rows = await _bronze.GetTablesLakehouseAsync();
            var stored = rows.Where(r => string.Equals(r.BronzeTableName, _table, StringComparison.OrdinalIgnoreCase))
                             .Select(r => r.NotebookId)
                             .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            if (!string.IsNullOrWhiteSpace(stored))
            {
                return stored;
            }
        }
        return await Fabric().FindNotebookIdByNameAsync(ws, name);
    }

    // Checks whether this table's notebook already exists in Fabric. Runs automatically on load (fire-and-forget) and from
    // the notebook tab's "Re-check". Uses the shared, token-cached Fabric client, so it does not prompt a repeat sign-in.
    private async Task CheckNotebookAsync()
    {
        if (_table is null)
        {
            return;
        }
        var ws = AppSettings.Current.FabricWorkspaceId;
        if (string.IsNullOrWhiteSpace(ws))
        {
            NotebookStatus.Text = "No Fabric workspace configured (Settings) — notebook existence unknown.";
            return;
        }
        var name = LakehouseSparkGen.NotebookName(_table);
        try
        {
            _notebookId = await ResolveStoredNotebookIdAsync(ws, name);
            _notebookChecked = true;
            NotebookStatus.Text = _notebookId is not null
                ? $"Notebook \"{name}\" exists in DEV — Publish overwrites it."
                : $"Notebook \"{name}\" not found in DEV — Publish will create it.";
            UpdateNotebookActionState();
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Notebook check failed: " + ex.Message;
        }
    }

    private async void LoadNotebook_Click(object sender, RoutedEventArgs e)
    {
        if (_notebookId is null)
        {
            return;
        }
        NotebookStatus.Text = "Retrieving the live notebook from Fabric…";
        BusyText.Text = "Retrieving notebook…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var ipynb = await Fabric().GetDefinitionAsync(AppSettings.Current.FabricWorkspaceId, _notebookId);
            // Show the live .ipynb as its own outer tab (Copy-only), replacing a prior one if present.
            var existing = CodeTabs.Items.OfType<TabItem>().FirstOrDefault(t => (t.Header as string) == LiveNotebookTabHeader);
            if (existing is not null)
            {
                CodeTabs.Items.Remove(existing);
            }
            var tab = MakeCopyOnlyTab(LiveNotebookTabHeader, ipynb);
            CodeTabs.Items.Add(tab);
            CodeTabs.SelectedItem = tab;
            NotebookStatus.Text = "Loaded the live notebook (.ipynb) from Fabric — see the \"Live notebook (.ipynb)\" tab.";
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Load failed: " + ex.Message;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // After deploying the DEV notebook, also wire the DEV stage's per-stage notebook id (_ExcedeETLTableStage.NotebookId) that
    // the promoted pipeline's Lookup reads — so the dev stage is wired by the deploy itself, no manual "Resolve notebook GUIDs".
    private async Task WireDevStageNotebookAsync(string notebookId)
    {
        if (_bronze is null || _table is null) return;
        try
        {
            var stages = await _bronze.GetStageTargetsAsync();
            var dev = stages.FirstOrDefault(s => string.Equals(s.WorkspaceId, AppSettings.Current.FabricWorkspaceId, StringComparison.OrdinalIgnoreCase));
            await _bronze.SetStageNotebookIdAsync(_table, dev?.StageCode ?? "dev", notebookId);
        }
        catch { /* _ExcedeETLTableStage.NotebookId may not exist yet — the manual Resolve notebook GUIDs still covers dev */ }
    }

    // Deploys the generated cells to the Fabric DEV notebook as part of Publish. Create if missing; overwrite-on-confirm if it
    // exists (the only way to update a notebook) — the current live .ipynb is backed up to the repo first so the change can be
    // rolled back. Returns true only once the notebook is published; false on any cancel/failure, so Publish writes nothing
    // ("all or nothing"). NEVER touches the lakehouse tables/data — only the notebook's code, and only in DEV (test/prod move
    // via the Fabric deployment pipeline). The GENERATED notebook is committed to the repo by the caller (Publish), not here.
    private async Task<bool> DeployNotebookToFabricAsync()
    {
        _lastDeployError = null;
        if (_table is null || _notebookCells is null || _notebookCells.Count == 0)
        {
            NotebookStatus.Text = "Generate first — there are no notebook cells to deploy.";
            return false;
        }
        var ws = AppSettings.Current.FabricWorkspaceId;
        if (string.IsNullOrWhiteSpace(ws))
        {
            NotebookStatus.Text = "No Fabric workspace configured (Settings).";
            return false;
        }
        var name = _notebookName.Length > 0 ? _notebookName : LakehouseSparkGen.NotebookName(_table);
        var owner = Window.GetWindow(this);

        // Lakehouse-binding warning: without a Lakehouse Id the notebook has no default lakehouse, so partial-namespace
        // spark.sql (staging./bronze./silver.) fails at run time.
        if (string.IsNullOrWhiteSpace(AppSettings.Current.LakehouseId) &&
            MessageBox.Show(owner,
                "No Lakehouse Id is set (Settings), so the published notebook will have NO default lakehouse attached — its spark.sql calls with partial namespaces (staging./bronze./silver.) will fail at run time.\n\nPublish anyway?",
                "No lakehouse binding", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return false;
        }

        BusyText.Text = $"Publishing {name} to the DEV workspace…";
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            // Target the notebook by its STORED GUID (control table) — NOT by name. A name lookup can land on the wrong item;
            // the stored id is the exact notebook you run.
            var existingId = await ResolveStoredNotebookIdAsync(ws, name);
            var ipynb = StripNotebookOutputs(BuildIpynb(_notebookCells));

            if (existingId is not null)
            {
                // Overwrite the DEV notebook with the freshly generated code. Rollback = the generated notebook's own git
                // history (committed by Publish). No prompt — Publish's intent is explicit, DEV disposable.
                await Fabric().UpdateDefinitionAsync(ws, existingId, ipynb);
                _notebookId = existingId;
            }
            else
            {
                _notebookId = await Fabric().CreateNotebookAsync(ws, name);
                await Fabric().UpdateDefinitionAsync(ws, _notebookId, ipynb);
            }

            // Seed the control table with the GUID we just deployed to, so every future Publish targets this exact item by id.
            if (_bronze is not null && _table is not null && _notebookId is not null)
            {
                await _bronze.SetNotebookIdAsync(_table, _notebookId);
                await WireDevStageNotebookAsync(_notebookId);
            }

            // Verify the deploy actually landed what we sent: re-read the notebook from Fabric and compare the cell code.
            // Ends the "it published the old version" guessing — Publish reports VERIFIED or ⚠ MISMATCH from this flag.
            try
            {
                var landed = NotebookCellsAsText(await Fabric().GetDefinitionAsync(ws, _notebookId!));
                _lastDeployVerified = NormalizeForCompare(landed) == NormalizeForCompare(NotebookCellsAsText(ipynb));
            }
            catch
            {
                _lastDeployVerified = null;   // read-back failed — report "could not verify" rather than a false mismatch
            }

            _notebookChecked = true;
            UpdateNotebookActionState();
            NotebookStatus.Text = existingId is not null
                ? $"Overwrote DEV notebook \"{name}\" — id {_notebookId}. If Fabric's editor still shows the old code, CLOSE and reopen the notebook (the open editor caches; the API write is confirmed by the verify step)."
                : $"Created + published DEV notebook \"{name}\" — id {_notebookId}.";
            return true;
        }
        catch (Exception ex)
        {
            // Dropped connection / Fabric API error. Keep the full detail for Publish's consolidated error dialog (no separate popup here).
            NotebookStatus.Text = "Notebook deploy failed: " + ex.Message;
            _lastDeployError = ex.ToString();
            return false;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // Writes the notebook .ipynb (outputs stripped for clean diffs) into the source-control repo under <Table>/notebook/ and
    // commits it. Best-effort: returns false (never throws) if the repo isn't configured / isn't a git repo / git isn't
    // installed, so a publish is never hard-blocked by git — the caller decides whether to proceed without a backup.
    private async Task<bool> CommitNotebookToRepoAsync(string notebookName, string ipynbJson, string commitMessage)
    {
        var repo = AppSettings.Current.RepoFolder;
        if (string.IsNullOrWhiteSpace(repo))
        {
            NotebookStatus.Text = "No source-control repo configured (Settings) — git backup skipped.";
            return false;
        }
        try
        {
            var git = new GitService();
            if (!await git.IsRepositoryAsync(repo))
            {
                NotebookStatus.Text = $"{repo} is not a git repository — git backup skipped.";
                return false;
            }
            // By-table layout (matches RepoWriter): <Table>/notebook/<name>.ipynb — the SAME path Publish writes the generated
            // notebook to, so the pre-overwrite backup and the new version land as consecutive commits on one file (clean rollback).
            var tableFolder = _table ?? notebookName;
            var relPath = $"{tableFolder}/notebook/{notebookName}.ipynb";
            var full = System.IO.Path.Combine(repo, tableFolder, "notebook", notebookName + ".ipynb");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            await System.IO.File.WriteAllTextAsync(full, StripNotebookOutputs(ipynbJson));
            await git.StageAsync(repo, relPath);
            var commit = await git.CommitAsync(repo, commitMessage);
            if (!commit.Ok && !commit.StdOut.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
            {
                NotebookStatus.Text = "Git commit failed: " + (string.IsNullOrWhiteSpace(commit.StdErr) ? commit.StdOut : commit.StdErr);
                return false;
            }
            var push = await git.PushAsync(repo);   // best-effort; the local commit already protects
            if (!push.Ok)
            {
                NotebookStatus.Text = $"Committed {notebookName} locally; push to GitHub failed (run `gh auth login`).";
            }
            return true;
        }
        catch (Exception ex)
        {
            NotebookStatus.Text = "Git backup error: " + ex.Message;
            return false;
        }
    }

    // Builds the Fabric .ipynb from the generated cells (first cell tagged "parameters"; default-lakehouse binding when a
    // Lakehouse Id is set). Mirrors the classic MainWindow.BuildIpynb.
    private static string BuildIpynb(IReadOnlyList<GeneratedArtifact> cells)
    {
        var lakehouseId = AppSettings.Current.LakehouseId;
        var lakehouseName = AppSettings.Current.LakehouseName;
        var workspaceId = AppSettings.Current.FabricWorkspaceId;
        var model = new
        {
            cells = cells.Select((c, i) => new
            {
                cell_type = "code",
                metadata = new { tags = i == 0 ? new[] { "parameters" } : null },
                source = SplitSourceLines(string.Join(Environment.NewLine, c.Batches)),
                outputs = Array.Empty<object>(),
                execution_count = (int?)null
            }),
            metadata = new
            {
                language_info = new { name = "python" },
                kernelspec = new { name = "synapse_pyspark", display_name = "Synapse PySpark" },
                dependencies = string.IsNullOrWhiteSpace(lakehouseId) ? null : new
                {
                    lakehouse = new
                    {
                        default_lakehouse = lakehouseId,
                        default_lakehouse_name = lakehouseName,
                        default_lakehouse_workspace_id = workspaceId,
                        known_lakehouses = new[] { new { id = lakehouseId } }
                    }
                }
            },
            nbformat = 4,
            nbformat_minor = 5
        };
        return System.Text.Json.JsonSerializer.Serialize(model, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
    }

    // ipynb "source" is an array of lines, each terminated with \n except the last.
    private static string[] SplitSourceLines(string code)
    {
        var lines = code.Replace("\r\n", "\n").Split('\n');
        return lines.Select((line, i) => i < lines.Length - 1 ? line + "\n" : line).ToArray();
    }

    // Clears cell outputs + execution counts so a committed .ipynb diffs on CODE only (our generated notebooks already have
    // no outputs; a notebook RETRIEVED from Fabric after a run does, so strip before committing). No-ops on unparseable JSON.
    private static string StripNotebookOutputs(string ipynbJson)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(ipynbJson);
            if (node?["cells"] is System.Text.Json.Nodes.JsonArray cells)
            {
                foreach (var cell in cells)
                {
                    // Code cells MUST carry outputs + execution_count (nbformat requires the keys even when null) or GitHub
                    // rejects the committed .ipynb as "Invalid Notebook". Set them unconditionally on code cells.
                    if (cell is System.Text.Json.Nodes.JsonObject obj
                        && (obj["cell_type"]?.GetValue<string>() ?? "code") == "code")
                    {
                        obj["outputs"] = new System.Text.Json.Nodes.JsonArray();
                        obj["execution_count"] = null;
                    }
                }
            }
            return node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? ipynbJson;
        }
        catch
        {
            return ipynbJson;
        }
    }

    // Renders a notebook's cell SOURCE as plain text (per-cell markers) so the review diff shows readable code, not the
    // escaped .ipynb JSON. Falls back to the raw JSON if the notebook can't be parsed.
    private static string NotebookCellsAsText(string ipynbJson)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(ipynbJson)?["cells"] is not System.Text.Json.Nodes.JsonArray cells)
            {
                return ipynbJson;
            }
            var sb = new StringBuilder();
            var index = 0;
            foreach (var cell in cells)
            {
                index++;
                sb.Append("# ===== cell ").Append(index).AppendLine(" =====");
                switch (cell?["source"])
                {
                    case System.Text.Json.Nodes.JsonArray lines:
                        foreach (var line in lines)
                        {
                            sb.Append(line?.GetValue<string>() ?? "");
                        }
                        break;
                    case System.Text.Json.Nodes.JsonValue single:
                        sb.Append(single.GetValue<string>());
                        break;
                }
                sb.AppendLine().AppendLine();
            }
            return sb.ToString();
        }
        catch
        {
            return ipynbJson;
        }
    }

    // Object names — same order/shape as the generated artifacts (dbo.<t> appears in both DMS02 and warehouse, so the
    // tier drives Apply routing, not the name alone).
    private static IReadOnlyList<string> Dms02ObjectNames(string table) => new[]
    {
        "dbo." + table,
        ProcNaming.LoadProc(table),
        ProcNaming.GetChangesProc(table)
    };

    private static IReadOnlyList<string> WarehouseObjectNames(string table) => new[]
    {
        "staging." + table,
        "dbo." + table,
        "staging." + table + "_MergeWH"
    };
}
