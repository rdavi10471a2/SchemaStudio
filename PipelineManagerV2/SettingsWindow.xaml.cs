using System;
using System.Collections.Generic;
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
/// Tabbed settings editor: Connections (VVG_Bronze, SchemaStudio, Excede db), Fabric (DEV authoring targets + interactive
/// sign-in), CI-CD (per-stage Fabric targets on dbo._Stage — lakehouse/warehouse ids + endpoint the promoted pipeline
/// resolves via @item()), Source control (output repo folder), and Behavior. App-level fields persist to appsettings.json
/// via <see cref="AppSettings.Save"/>; the CI-CD grid persists to _Stage via
/// <see cref="PipelineRepository.SaveStageTargetsAsync"/>. Each connection offers a Test button
/// (<see cref="PipelineRepository.TestConnectionAsync"/>).
/// </summary>
public partial class SettingsWindow : Window
{
    private List<StageTarget> _stageTargets = new();

    public SettingsWindow()
    {
        InitializeComponent();
        BronzeTextBox.Text = AppSettings.Current.ConnectionString;
        SchemaStudioTextBox.Text = AppSettings.Current.SchemaStudioConnectionString;
        ExcedeDatabaseTextBox.Text = AppSettings.Current.ExcedeDatabase;
        GoldWarehouseTextBox.Text = AppSettings.Current.GoldWarehouseConnectionString;
        GoldWarehouseNameTextBox.Text = AppSettings.Current.GoldWarehouseCatalog;
        LakehouseNameTextBox.Text = AppSettings.Current.LakehouseName;
        LakehouseIdTextBox.Text = AppSettings.Current.LakehouseId;
        FabricWorkspaceTextBox.Text = AppSettings.Current.FabricWorkspaceId;
        FabricClientIdTextBox.Text = AppSettings.Current.FabricClientId;
        FabricTenantIdTextBox.Text = AppSettings.Current.FabricTenantId;
        RepoFolderTextBox.Text = AppSettings.Current.RepoFolder;
        ConfirmClearCheckBox.IsChecked = AppSettings.Current.ConfirmClearGeneratedOnSwitch;
        Loaded += async (_, _) => await LoadStageTargetsAsync();
    }

    // Loads the per-stage targets from dbo._Stage into the CI-CD grid. Tolerates the columns not existing yet (before the
    // _Stage ALTER is applied) by surfacing a hint instead of throwing.
    private async Task LoadStageTargetsAsync()
    {
        var conn = BronzeTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(conn))
        {
            StageTargetsStatus.Text = "Set the VVG_Bronze connection (Connections tab) to edit per-stage targets.";
            return;
        }
        try
        {
            _stageTargets = await new PipelineRepository(conn).GetStageTargetsAsync();
            StageTargetsGrid.ItemsSource = _stageTargets;
            StageTargetsStatus.Foreground = Brushes.Gray;
            StageTargetsStatus.Text = _stageTargets.Count == 0
                ? "No stages found in dbo._Stage."
                : $"{_stageTargets.Count} stage(s). Edits write to dbo._Stage when you click Save.";
        }
        catch (Exception ex)
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = "Could not load _Stage targets — apply the _Stage ALTER " +
                "(WorkspaceName/WorkspaceId/LakehouseId/WarehouseId/WarehouseEndpoint) first. " + ex.Message;
        }
    }

    private async void TestBronze_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(BronzeTextBox.Text, BronzeStatus);

    private async void TestSchemaStudio_Click(object sender, RoutedEventArgs e) =>
        await TestAsync(SchemaStudioTextBox.Text, SchemaStudioStatus);

    private async void TestGoldWarehouse_Click(object sender, RoutedEventArgs e)
    {
        var conn = GoldWarehouseTextBox.Text;
        var name = GoldWarehouseNameTextBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(conn) && !string.IsNullOrWhiteSpace(name))
        {
            try { conn = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(conn) { InitialCatalog = name }.ConnectionString; }
            catch { /* fall back to the raw string */ }
        }
        await TestAsync(conn, GoldWarehouseStatus);
    }

    private static async Task TestAsync(string connectionString, TextBlock status)
    {
        status.Foreground = Brushes.Black;
        status.Text = "Testing…";
        try
        {
            await new PipelineRepository(connectionString.Trim()).TestConnectionAsync();
            status.Foreground = Brushes.Green;
            status.Text = "Connection succeeded.";
        }
        catch (Exception ex)
        {
            status.Foreground = Brushes.Red;
            status.Text = "Failed: " + ex.Message;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Save(
            BronzeTextBox.Text.Trim(),
            SchemaStudioTextBox.Text.Trim(),
            GoldWarehouseTextBox.Text.Trim(),
            GoldWarehouseNameTextBox.Text.Trim(),
            ExcedeDatabaseTextBox.Text.Trim(),
            LakehouseNameTextBox.Text.Trim(),
            LakehouseIdTextBox.Text.Trim(),
            ConfirmClearCheckBox.IsChecked == true,
            FabricWorkspaceTextBox.Text.Trim(),
            FabricClientIdTextBox.Text.Trim(),
            FabricTenantIdTextBox.Text.Trim(),
            RepoFolderTextBox.Text.Trim());

        if (_stageTargets.Count > 0)
        {
            try
            {
                // Flush any in-progress grid cell edit into the bound objects before writing.
                StageTargetsGrid.CommitEdit(DataGridEditingUnit.Row, true);
                await new PipelineRepository(BronzeTextBox.Text.Trim()).SaveStageTargetsAsync(_stageTargets);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    "App settings were saved, but the per-stage CI-CD targets could not be written to dbo._Stage:\n\n" + ex.Message,
                    "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        DialogResult = true;
        Close();
    }

    // Resolve-by-name: from the Workspace NAME the operator typed, look up the workspace id, then the lakehouse + warehouse
    // (by their configured names, same across stages) in that workspace, and fill the row's GUIDs + endpoint. No GUID typing.
    private async void FillFromName_Click(object sender, RoutedEventArgs e)
    {
        if (StageTargetsGrid.SelectedItem is not StageTarget t)
        {
            StageTargetsStatus.Foreground = Brushes.Gray;
            StageTargetsStatus.Text = "Select a stage row first.";
            return;
        }
        StageTargetsGrid.CommitEdit(DataGridEditingUnit.Row, true);   // flush the typed Workspace name into the row
        if (string.IsNullOrWhiteSpace(t.WorkspaceName))
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = $"{t.StageName}: type the Workspace name first.";
            return;
        }
        StageTargetsStatus.Foreground = Brushes.Gray;
        StageTargetsStatus.Text = $"Resolving {t.WorkspaceName} by name…";
        try
        {
            var fabric = new FabricNotebookClient(AppSettings.Current.FabricClientId, AppSettings.Current.FabricTenantId);
            await fabric.PrimeAsync();

            var wsId = await fabric.FindWorkspaceIdByNameAsync(t.WorkspaceName.Trim());
            if (string.IsNullOrWhiteSpace(wsId))
            {
                StageTargetsStatus.Foreground = Brushes.Firebrick;
                StageTargetsStatus.Text = $"Workspace \"{t.WorkspaceName}\" not found (check the name / your access).";
                return;
            }
            t.WorkspaceId = wsId;

            // Lakehouse + warehouse share a NAME across stages (promoted items keep their name) — use the app's configured names.
            var lakehouseName = AppSettings.Current.LakehouseName;
            var warehouseName = AppSettings.Current.GoldWarehouseCatalog;

            if (!string.IsNullOrWhiteSpace(lakehouseName))
            {
                var lhId = await fabric.FindLakehouseIdByNameAsync(wsId, lakehouseName);
                if (!string.IsNullOrWhiteSpace(lhId)) t.LakehouseId = lhId;
            }
            if (!string.IsNullOrWhiteSpace(warehouseName))
            {
                var whId = await fabric.FindWarehouseIdByNameAsync(wsId, warehouseName);
                if (!string.IsNullOrWhiteSpace(whId))
                {
                    t.WarehouseId = whId;
                    var endpoint = await fabric.GetWarehouseEndpointAsync(wsId, whId);
                    if (!string.IsNullOrWhiteSpace(endpoint)) t.WarehouseEndpoint = endpoint;
                }
            }

            StageTargetsGrid.Items.Refresh();
            StageTargetsStatus.Text = $"{t.StageName} filled from names — workspace ✓"
                + (string.IsNullOrWhiteSpace(t.LakehouseId) ? "   lakehouse: not found" : "   lakehouse ✓")
                + (string.IsNullOrWhiteSpace(t.WarehouseId) ? "   warehouse: not found" : "   warehouse ✓")
                + "   ·   click Save to persist to _Stage.";
        }
        catch (Exception ex)
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = "Fill from name failed: " + ex.Message;
        }
    }

    // Resolves the selected stage row's stored GUIDs back to their Fabric DISPLAY NAMES and shows them inline — so a target
    // can be verified by reading "VVG_Data_Test / Bronze_Source_System_Lakehouse / VVG_GoldWarehouse" instead of eyeballing a
    // GUID in a Fabric page that never shows the workspace. A bad or missing id shows "NOT FOUND".
    private async void VerifyNames_Click(object sender, RoutedEventArgs e)
    {
        if (StageTargetsGrid.SelectedItem is not StageTarget t)
        {
            StageTargetsStatus.Foreground = Brushes.Gray;
            StageTargetsStatus.Text = "Select a stage row first.";
            return;
        }
        StageTargetsStatus.Foreground = Brushes.Gray;
        StageTargetsStatus.Text = $"Resolving {t.StageName} names from Fabric…";
        try
        {
            var fabric = new FabricNotebookClient(AppSettings.Current.FabricClientId, AppSettings.Current.FabricTenantId);
            await fabric.PrimeAsync();

            var ws = string.IsNullOrWhiteSpace(t.WorkspaceId)
                ? "(no id)" : await fabric.GetWorkspaceDisplayNameAsync(t.WorkspaceId) ?? "NOT FOUND";
            var lh = string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.LakehouseId)
                ? "(no id)" : await fabric.GetItemDisplayNameAsync(t.WorkspaceId, t.LakehouseId) ?? "NOT FOUND";
            var wh = string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.WarehouseId)
                ? "(no id)" : await fabric.GetItemDisplayNameAsync(t.WorkspaceId, t.WarehouseId) ?? "NOT FOUND";

            // The warehouse endpoint is a free-text field that can drift from the warehouse artifactId (exactly what fails a Copy).
            // Pull Fabric's REAL endpoint for this warehouse and flag a mismatch against what's stored.
            var endpointNote = "";
            if (!string.IsNullOrWhiteSpace(t.WorkspaceId) && !string.IsNullOrWhiteSpace(t.WarehouseId))
            {
                var realEndpoint = await fabric.GetWarehouseEndpointAsync(t.WorkspaceId, t.WarehouseId);
                var stored = (t.WarehouseEndpoint ?? "").Trim();
                if (string.IsNullOrWhiteSpace(realEndpoint))
                    endpointNote = "   ·   endpoint: (could not read)";
                else if (string.Equals(realEndpoint, stored, StringComparison.OrdinalIgnoreCase))
                    endpointNote = $"   ·   endpoint ✓ {realEndpoint}";
                else
                    endpointNote = $"   ·   ⚠ ENDPOINT MISMATCH — stored: {stored}   actual: {realEndpoint}";
            }

            StageTargetsStatus.Foreground = endpointNote.Contains("MISMATCH") ? Brushes.Firebrick : Brushes.Gray;
            StageTargetsStatus.Text = $"{t.StageName} →  workspace: {ws}   ·   lakehouse: {lh}   ·   warehouse: {wh}{endpointNote}";
        }
        catch (Exception ex)
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = "Verify failed: " + ex.Message;
        }
    }

    private void OpenWorkspace_Click(object sender, RoutedEventArgs e) =>
        OpenFabricItem(t => string.IsNullOrWhiteSpace(t.WorkspaceId)
            ? null : $"https://app.powerbi.com/groups/{t.WorkspaceId}/list?experience=power-bi", "Workspace Id");

    private void OpenLakehouse_Click(object sender, RoutedEventArgs e) =>
        OpenFabricItem(t => string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.LakehouseId)
            ? null : $"https://app.powerbi.com/groups/{t.WorkspaceId}/lakehouses/{t.LakehouseId}?experience=power-bi", "Workspace Id + Lakehouse Id");

    private void OpenWarehouse_Click(object sender, RoutedEventArgs e) =>
        OpenFabricItem(t => string.IsNullOrWhiteSpace(t.WorkspaceId) || string.IsNullOrWhiteSpace(t.WarehouseId)
            ? null : $"https://app.powerbi.com/groups/{t.WorkspaceId}/warehouses/{t.WarehouseId}?experience=power-bi", "Workspace Id + Warehouse Id");

    // Opens the selected stage row's Fabric item in the default browser, so each stored GUID can be eyeballed against the real item.
    private void OpenFabricItem(Func<StageTarget, string?> urlFor, string needs)
    {
        if (StageTargetsGrid.SelectedItem is not StageTarget target)
        {
            StageTargetsStatus.Foreground = Brushes.Gray;
            StageTargetsStatus.Text = "Select a stage row first.";
            return;
        }
        var url = urlFor(target);
        if (string.IsNullOrWhiteSpace(url))
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = $"{target.StageName}: fill the {needs} first.";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StageTargetsStatus.Foreground = Brushes.Firebrick;
            StageTargetsStatus.Text = "Open failed: " + ex.Message;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
