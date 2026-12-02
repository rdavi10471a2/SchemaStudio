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
using PipelineManagerV2.Models;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Release / promote view (READ-ONLY): the COMMITTED (git HEAD) scripts you run yourself to move a table to TEST / PROD.
/// DMS02 is shared across environments, so it is omitted (apply once in DEV). Shows the warehouse objects + a lakehouse DROP
/// block (Spark SQL — the app has no lakehouse connection, so it is copy-to-run) + the committed notebook (promoted to
/// test/prod by the Fabric deployment pipeline; shown for reference). Always reads the latest commit, and warns when the
/// working copy has uncommitted changes so a stale script is never promoted.
/// </summary>
public partial class ReleaseEditorControl : UserControl
{
    private string? _table;

    public ReleaseEditorControl() => InitializeComponent();

    public async Task LoadAsync(string table)
    {
        _table = table;
        HeaderText.Text = $"{table}  ▸  Release (promote to a stage)";
        await LoadStagesAsync();   // cockpit stage picker — independent of the committed-scripts load below
        BusyText.Text = $"Loading {table}…";
        BusyOverlay.Visibility = Visibility.Visible;
        Tabs.Items.Clear();
        StaleBanner.Visibility = Visibility.Collapsed;
        try
        {
            var repo = AppSettings.Current.RepoFolder;
            if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            {
                ShowMessageTab("No output repository configured (Settings) — Publish a table first (Deploy / CI-CD) to create the committed scripts.");
                return;
            }
            var git = new GitService();
            if (!await git.IsRepositoryAsync(repo))
            {
                ShowMessageTab($"{repo} is not a git repository yet — Publish on Deploy / CI-CD to create and commit the scripts.");
                return;
            }

            var folder = SanitizeFolder(table);

            // Warehouse objects (committed), in apply order: staging table, gold table, merge proc.
            var warehouse = new List<(string Name, string Content)>();
            foreach (var obj in WarehouseObjectNames(table))
            {
                var rel = $"{folder}/Gold_warehouse/{SanitizeFolder(obj)}.sql";
                warehouse.Add((obj, await git.ShowAsync(repo, $"HEAD:{rel}")));
            }

            // Notebook (committed, readable .py). Promoted by the Fabric deployment pipeline — reference only.
            var notebookPy = await git.ShowAsync(repo, $"HEAD:{folder}/notebook/{LakehouseSparkGen.NotebookName(table)}.py");

            // Uncommitted-changes guard: if the working tree has changes under this table's folder, the committed scripts lag.
            var status = await git.StatusAsync(repo, folder);
            if (!string.IsNullOrWhiteSpace(status.StdOut))
            {
                StaleText.Text = $"⚠ You have uncommitted changes for {table} in the output repo. These scripts show the LAST COMMITTED version — Publish on Deploy / CI-CD before promoting, or you will deploy a stale script.";
                StaleBanner.Visibility = Visibility.Visible;
            }

            Tabs.Items.Add(BuildWarehouseTab(warehouse));
            Tabs.Items.Add(BuildSingleTab("Lakehouse drops", BuildLakehouseDrops(table),
                "Spark SQL — run in a Fabric notebook cell (the app has no lakehouse connection), then re-run the notebook to recreate the tables."));
            Tabs.Items.Add(BuildSingleTab("Notebook (reference)",
                string.IsNullOrEmpty(notebookPy) ? "(not committed yet — Publish first)" : notebookPy,
                "Promoted to test/prod by the Fabric deployment pipeline. The readable .py of the committed notebook, shown for reference."));
            Tabs.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            ShowMessageTab("Load failed: " + ex.Message);
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    // ---- Promotion cockpit (per-stage) ----

    private StageTarget? SelectedStage => StageCombo.SelectedItem as StageTarget;

    // Loads the stage picker from dbo._Stage; defaults to the first non-dev stage (you promote to Test first).
    private async Task LoadStagesAsync()
    {
        try
        {
            var stages = await new PipelineRepository(AppSettings.Current.ConnectionString).GetStageTargetsAsync();
            StageCombo.ItemsSource = stages;
            if (stages.Count == 0)
            {
                CockpitStatus.Text = "No stages found — set per-stage targets in Settings ▸ CI-CD.";
                return;
            }
            var idx = stages.FindIndex(s => !string.Equals(s.StageCode, "dev", StringComparison.OrdinalIgnoreCase));
            StageCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        catch
        {
            CockpitStatus.Text = "Stage targets unavailable — apply the _Stage ALTER and set targets in Settings ▸ CI-CD.";
        }
    }

    private void StageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Step1Status is null) return;   // guard: fires before the named elements exist is impossible, but cheap
        Step1Status.Text = Step3Status.Text = Step4Status.Text = "";
        CockpitStatus.Text = SelectedStage is StageTarget t ? $"Promoting {_table} to {t.StageName}." : "";
    }

    private static FabricNotebookClient NewFabric() =>
        new(AppSettings.Current.FabricClientId, AppSettings.Current.FabricTenantId);

    // Step 1 — resolve the selected stage's stored GUIDs back to Fabric names + check the warehouse endpoint.
    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStage is not StageTarget t) { Step1Status.Text = "Pick a stage."; return; }
        Step1Status.Foreground = Brushes.Gray;
        Step1Status.Text = "Resolving…";
        try
        {
            var fabric = NewFabric();
            await fabric.PrimeAsync();
            var ws = string.IsNullOrWhiteSpace(t.WorkspaceId) ? "(no id)" : await fabric.GetWorkspaceDisplayNameAsync(t.WorkspaceId) ?? "NOT FOUND";
            var lh = string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.LakehouseId) ? "(no id)" : await fabric.GetItemDisplayNameAsync(t.WorkspaceId, t.LakehouseId) ?? "NOT FOUND";
            var wh = string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.WarehouseId) ? "(no id)" : await fabric.GetItemDisplayNameAsync(t.WorkspaceId, t.WarehouseId) ?? "NOT FOUND";
            var endpointNote = "";
            if (!string.IsNullOrWhiteSpace(t.WorkspaceId) && !string.IsNullOrWhiteSpace(t.WarehouseId))
            {
                var real = await fabric.GetWarehouseEndpointAsync(t.WorkspaceId, t.WarehouseId);
                var stored = (t.WarehouseEndpoint ?? "").Trim();
                endpointNote = string.IsNullOrWhiteSpace(real) ? "   · endpoint: (could not read)"
                    : string.Equals(real, stored, StringComparison.OrdinalIgnoreCase) ? "   · endpoint ✓"
                    : $"   · ⚠ ENDPOINT MISMATCH (stored {stored} / actual {real})";
            }
            Step1Status.Foreground = endpointNote.Contains("MISMATCH") ? Brushes.Firebrick : Brushes.Gray;
            Step1Status.Text = $"workspace: {ws} · lakehouse: {lh} · warehouse: {wh}{endpointNote}";
        }
        catch (Exception ex) { Step1Status.Foreground = Brushes.Firebrick; Step1Status.Text = "Verify failed: " + ex.Message; }
    }

    private void OpenFabric_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://app.fabric.microsoft.com") { UseShellExecute = true }); }
        catch (Exception ex) { CockpitStatus.Text = "Open failed: " + ex.Message; }
    }

    // Step 3 — resolve this table's notebook GUID for the selected stage BY NAME → _ExcedeETLTableStage.NotebookId.
    private async void ResolveNotebook_Click(object sender, RoutedEventArgs e)
    {
        if (_table is null || SelectedStage is not StageTarget t) { Step3Status.Text = "Pick a stage."; return; }
        if (string.IsNullOrWhiteSpace(t.WorkspaceId)) { Step3Status.Foreground = Brushes.Firebrick; Step3Status.Text = "No workspace id — Fill from name in Settings ▸ CI-CD."; return; }
        Step3Status.Foreground = Brushes.Gray;
        Step3Status.Text = "Resolving notebook…";
        try
        {
            var fabric = NewFabric();
            await fabric.PrimeAsync();
            var name = LakehouseSparkGen.NotebookName(_table);
            var id = await fabric.FindNotebookIdByNameAsync(t.WorkspaceId, name);
            if (string.IsNullOrWhiteSpace(id)) { Step3Status.Foreground = Brushes.Firebrick; Step3Status.Text = $"{name} not found in {t.StageName}'s workspace."; return; }
            await new PipelineRepository(AppSettings.Current.ConnectionString).SetStageNotebookIdAsync(_table, t.StageCode, id);
            Step3Status.Foreground = Brushes.Gray;
            Step3Status.Text = $"✓ {name} → {t.StageName}";
        }
        catch (Exception ex) { Step3Status.Foreground = Brushes.Firebrick; Step3Status.Text = "Resolve failed: " + ex.Message; }
    }

    // Step 4 — generate this table's warehouse DDL and apply it to the selected stage's warehouse (DROP+CREATE). Same
    // GenerationService the Dev apply uses, with the gold connection's Data Source swapped to the stage's endpoint.
    private async void DeployWarehouse_Click(object sender, RoutedEventArgs e)
    {
        if (_table is null || SelectedStage is not StageTarget t) { Step4Status.Text = "Pick a stage."; return; }
        if (string.IsNullOrWhiteSpace(t.WarehouseEndpoint)) { Step4Status.Foreground = Brushes.Firebrick; Step4Status.Text = "No warehouse endpoint — set it in Settings ▸ CI-CD."; return; }
        if (string.IsNullOrWhiteSpace(AppSettings.Current.GoldWarehouseConnectionString)) { Step4Status.Foreground = Brushes.Firebrick; Step4Status.Text = "Set the Gold Warehouse connection (Settings ▸ Fabric)."; return; }
        if (MessageBox.Show(Window.GetWindow(this),
                $"Apply the WAREHOUSE DDL for \"{_table}\" to the {t.StageName} warehouse?\n\n"
                + $"Workspace: {t.WorkspaceName}\n\n"
                + "DROP + CREATE — the staging/gold tables and the MergeWH proc are recreated (data reloads on the next run). "
                + "The warehouse item must already exist in that stage.",
                "Deploy warehouse DDL", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }
        Step4Status.Foreground = Brushes.Gray;
        Step4Status.Text = $"Deploying to {t.StageName}…";
        try
        {
            var bronzeDatabase = string.IsNullOrWhiteSpace(AppSettings.Current.ConnectionString)
                ? "" : new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.ConnectionString).InitialCatalog;
            var repo = new PipelineRepository(AppSettings.Current.ConnectionString);
            var gen = new GenerationService(repo, AppSettings.Current.ExcedeDatabase, bronzeDatabase, AppSettings.Current.SchemaStudioConnectionString);
            var result = await gen.GenerateAsync(_table);

            var stageConn = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(AppSettings.Current.GoldWarehouseConnectionResolved)
            {
                DataSource = t.WarehouseEndpoint
            }.ConnectionString;
            var warehouse = new PipelineRepository(stageConn);
            foreach (var artifact in result.Warehouse)
            {
                await warehouse.ExecuteBatchesAsync(artifact.Batches);
            }
            Step4Status.Text = $"✓ {result.Warehouse.Count} objects → {t.StageName}";
        }
        catch (Exception ex) { Step4Status.Foreground = Brushes.Firebrick; Step4Status.Text = "Deploy failed: " + ex.Message; }
    }

    // Warehouse tab: a "Copy all (in order)" bar + one inner tab per object, each a read-only box with its own Copy.
    private TabItem BuildWarehouseTab(List<(string Name, string Content)> objects)
    {
        var inner = new TabControl { BorderThickness = new Thickness(0), TabStripPlacement = Dock.Left };
        foreach (var o in objects)
        {
            var content = string.IsNullOrEmpty(o.Content) ? "(not committed yet — Publish first)" : o.Content;
            inner.Items.Add(new TabItem { Header = o.Name, Content = CodePanel(content) });
        }

        var all = string.Join(Environment.NewLine + "GO" + Environment.NewLine,
            objects.Where(o => !string.IsNullOrEmpty(o.Content)).Select(o => o.Content));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(NewCopyButton("Copy all (Warehouse, in order)", all));
        bar.Children.Add(new TextBlock
        {
            Text = "Run against the test/prod WAREHOUSE connection.",
            Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
        });

        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(inner);
        return new TabItem { Header = "Warehouse (committed)", Content = dock };
    }

    private TabItem BuildSingleTab(string header, string content, string note)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(NewCopyButton("Copy", content));
        bar.Children.Add(new TextBlock
        {
            Text = note, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap
        });

        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(NewCodeBox(content));
        return new TabItem { Header = header, Content = dock };
    }

    private UIElement CodePanel(string content)
    {
        var copy = NewCopyButton("Copy", content);
        copy.Margin = new Thickness(0, 6, 0, 6);
        var dock = new DockPanel();
        DockPanel.SetDock(copy, Dock.Top);
        dock.Children.Add(copy);
        dock.Children.Add(NewCodeBox(content));
        return dock;
    }

    private void ShowMessageTab(string message)
    {
        Tabs.Items.Clear();
        Tabs.Items.Add(new TabItem
        {
            Header = "Release",
            Content = new TextBlock { Text = message, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) }
        });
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

    private static Button NewCopyButton(string label, string code)
    {
        var button = new Button { Content = label, Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 6, 0), Tag = code };
        button.Click += (sender, _) =>
        {
            try { Clipboard.SetText((sender as Button)?.Tag as string ?? ""); }
            catch { /* clipboard momentarily busy */ }
        };
        return button;
    }

    private static string BuildLakehouseDrops(string table)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- Lakehouse drops — run in a Fabric notebook cell (Spark SQL, NOT SSMS).");
        sb.AppendLine("-- Drop these, then re-run the notebook/pipeline to recreate the tables with the new schema.");
        sb.AppendLine("-- (Only silver is needed when you merely excluded a column; bronze changes only when a SOURCE column is added. All are IF EXISTS, so running the whole block is safe.)");
        sb.AppendLine($"DROP TABLE IF EXISTS {LakehouseSparkGen.StagingTable(table)};");
        sb.AppendLine($"DROP TABLE IF EXISTS {LakehouseSparkGen.BronzeTable(table)};");
        sb.AppendLine($"DROP TABLE IF EXISTS {LakehouseSparkGen.SilverTable(table)};");
        return sb.ToString();
    }

    // Same object names + file-name sanitisation the Deploy node / RepoWriter use, so the committed paths line up.
    private static IReadOnlyList<string> WarehouseObjectNames(string table) => new[]
    {
        "staging." + table,
        "dbo." + table,
        "staging." + table + "_MergeWH"
    };

    private static string SanitizeFolder(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(c, '_');
        }
        return value;
    }
}
