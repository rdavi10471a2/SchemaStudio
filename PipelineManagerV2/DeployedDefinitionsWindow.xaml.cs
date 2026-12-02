using System;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.SqlClient;
using PipelineManagerV2.Configuration;
using PipelineManagerV2.Data;
using PipelineManagerV2.Services;

namespace PipelineManagerV2;

/// <summary>
/// Read-only viewer for the DEPLOYED definition of a table's objects, read LIVE from each source: DMS02 bronze
/// (VVG_Bronze, SQL MI), the gold warehouse, and the lakehouse (via its SQL analytics endpoint). A left-hand tree lists
/// the objects grouped by level; pick one and its source loads on demand in the pane on the right (fetched once, then
/// cached). Procs via OBJECT_DEFINITION (verbatim, comments included); tables reconstructed from the catalog
/// (INFORMATION_SCHEMA — NO SMO), the same way the SQL editor's "Script as CREATE" works (columns only, no constraints).
/// The lakehouse endpoint is the OneLake mirror, so a just-written Delta table can lag briefly. Nothing here executes
/// against any server — read-only.
/// </summary>
public partial class DeployedDefinitionsWindow : Window
{
    private readonly string _table;
    private readonly PipelineRepository _bronze;

    // Lakehouse SQL-endpoint repo is built lazily on first lakehouse selection (needs a REST call + an Azure SQL token).
    private PipelineRepository? _lakehouseRepo;
    private bool _lakehouseTried;
    private string? _lakehouseError;

    public DeployedDefinitionsWindow(string table, PipelineRepository bronzeRepo)
    {
        _table = table;
        _bronze = bronzeRepo;
        InitializeComponent();
        Title = $"Deployed definitions — {table}";
        BuildTree();
    }

    // One selectable object in the tree. Source is fetched lazily on first selection and cached here.
    private sealed class ObjSpec
    {
        public string Name = "";
        public bool IsTable;
        public bool Lakehouse;            // true → fetch via the lazily-built lakehouse SQL-endpoint repo
        public PipelineRepository? Repo;  // null for lakehouse nodes (resolved on demand)
        public string? Cached;
    }

    private void BuildTree()
    {
        var dms02 = new TreeViewItem { Header = "DMS02 bronze (VVG_Bronze)", IsExpanded = true };
        dms02.Items.Add(ObjNode("dbo." + _table + "  (table)", "dbo." + _table, true, _bronze));
        dms02.Items.Add(ObjNode(Leaf(ProcNaming.LoadProc(_table)) + "  (proc)", ProcNaming.LoadProc(_table), false, _bronze));
        dms02.Items.Add(ObjNode(Leaf(ProcNaming.GetChangesProc(_table)) + "  (proc)", ProcNaming.GetChangesProc(_table), false, _bronze));
        Nav.Items.Add(dms02);

        var s = AppSettings.Current;
        if (!string.IsNullOrWhiteSpace(s.LakehouseId) && !string.IsNullOrWhiteSpace(s.FabricWorkspaceId)
            && !string.IsNullOrWhiteSpace(s.LakehouseName))
        {
            var lake = new TreeViewItem { Header = "Lakehouse (" + s.LakehouseName + ")", IsExpanded = true };
            // Spark stores its Delta table names LOWERCASE; staging is created by the Copy activity so it keeps the source
            // casing. The lakehouse reads are case-insensitive anyway, so the labels just mirror what's actually stored.
            var lt = _table.ToLowerInvariant();
            lake.Items.Add(LakeNode("staging." + _table + "  (delta)", "staging." + _table));
            lake.Items.Add(LakeNode("bronze." + lt + "  (delta)", "bronze." + lt));
            lake.Items.Add(LakeNode("silver." + lt + "  (delta)", "silver." + lt));
            // goldstaging = a temp lakehouse schema: INSERT OVERWRITE from silver, then the Copy SOURCE into the gold warehouse.
            lake.Items.Add(LakeNode("goldstaging." + lt + "  (delta)", "goldstaging." + lt));
            Nav.Items.Add(lake);
        }

        if (s.HasGoldWarehouseConnection)
        {
            var wh = new PipelineRepository(s.GoldWarehouseConnectionResolved);
            var gold = new TreeViewItem { Header = "Gold warehouse", IsExpanded = true };
            gold.Items.Add(ObjNode("staging." + _table + "  (table)", "staging." + _table, true, wh));
            gold.Items.Add(ObjNode("dbo." + _table + "  (table)", "dbo." + _table, true, wh));
            gold.Items.Add(ObjNode("staging." + _table + "_MergeWH  (proc)", "staging." + _table + "_MergeWH", false, wh));
            Nav.Items.Add(gold);
        }
    }

    private static TreeViewItem ObjNode(string header, string name, bool isTable, PipelineRepository repo)
        => new() { Header = header, Tag = new ObjSpec { Name = name, IsTable = isTable, Repo = repo } };

    private static TreeViewItem LakeNode(string header, string name)
        => new() { Header = header, Tag = new ObjSpec { Name = name, IsTable = true, Lakehouse = true } };

    private async void Nav_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: ObjSpec spec })
        {
            // A level header (or nothing) is selected — clear the pane.
            HeaderText.Text = "Select an object on the left.";
            SourceBox.Text = "";
            CopyButton.IsEnabled = false;
            return;
        }

        HeaderText.Text = spec.Name;
        CopyButton.IsEnabled = false;

        if (spec.Cached is null)
        {
            SourceBox.Text = "Reading…";
            if (spec.Lakehouse)
            {
                var repo = await EnsureLakehouseRepoAsync();
                spec.Cached = repo is null
                    ? "-- Lakehouse SQL analytics endpoint unavailable.\n-- " + (_lakehouseError ?? "Could not connect.")
                    : await TableCreateAsync(repo, spec.Name, caseInsensitive: true);
            }
            else
            {
                spec.Cached = spec.IsTable
                    ? await TableCreateAsync(spec.Repo!, spec.Name)
                    : await ProcAsync(spec.Repo!, spec.Name);
            }
        }

        SourceBox.Text = spec.Cached;
        CopyButton.IsEnabled = true;
    }

    // Builds (once) a repo over the lakehouse's SQL analytics endpoint: resolve the endpoint host via Fabric REST, get an
    // Azure SQL token for the signed-in user, and connect token-authed. Returns null (with _lakehouseError set) on failure.
    private async Task<PipelineRepository?> EnsureLakehouseRepoAsync()
    {
        if (_lakehouseRepo is not null) return _lakehouseRepo;
        if (_lakehouseTried) return null;
        _lakehouseTried = true;
        try
        {
            var s = AppSettings.Current;
            var fabric = DeployEditorControl.SharedFabric();
            var host = await fabric.GetLakehouseSqlEndpointAsync(s.FabricWorkspaceId, s.LakehouseId);
            if (string.IsNullOrWhiteSpace(host))
            {
                _lakehouseError = "The lakehouse has no SQL analytics endpoint yet (not provisioned), or it could not be resolved.";
                return null;
            }
            var token = await fabric.GetDatabaseTokenAsync();
            var cs = new SqlConnectionStringBuilder
            {
                DataSource = host,
                InitialCatalog = s.LakehouseName,
                ConnectTimeout = 30
            }.ConnectionString;
            _lakehouseRepo = new PipelineRepository(cs, token);
            return _lakehouseRepo;
        }
        catch (Exception ex)
        {
            _lakehouseError = ex.Message;
            return null;
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(SourceBox.Text); } catch { /* clipboard momentarily busy */ }
    }

    private static string Leaf(string name)
    {
        var parts = name.Replace("[", "").Replace("]", "").Split('.');
        return parts[^1];
    }

    // Verbatim module text (proc/view/function) via OBJECT_DEFINITION.
    private static async Task<string> ProcAsync(PipelineRepository repo, string name)
    {
        try
        {
            var def = await repo.GetModuleDefinitionAsync(name);
            return string.IsNullOrWhiteSpace(def) ? $"-- {name}: not found in the database." : def!;
        }
        catch (Exception ex)
        {
            return $"-- Could not read {name}:\n-- {ex.Message}";
        }
    }

    // Reconstruct a CREATE TABLE from the catalog columns — SQL stores no CREATE text, so this mirrors "Script as CREATE".
    private static async Task<string> TableCreateAsync(PipelineRepository repo, string name, bool caseInsensitive = false)
    {
        try
        {
            var cols = await repo.GetDeployedTableColumnsAsync(name, caseInsensitive);
            if (cols.Count == 0) return $"-- {name}: not found in the database.";

            var parts = name.Replace("[", "").Replace("]", "").Split('.');
            var schema = parts.Length >= 2 ? parts[^2] : "dbo";
            var tbl = parts[^1];

            var sb = new StringBuilder();
            sb.AppendLine("-- Reconstructed from the catalog (no CREATE text is stored); columns only, no constraints/PK.");
            sb.AppendLine($"CREATE TABLE [{schema}].[{tbl}]");
            sb.AppendLine("(");
            for (var i = 0; i < cols.Count; i++)
            {
                sb.Append(i == 0 ? "      " : "    , ");
                sb.AppendLine($"[{cols[i].Name}] {cols[i].TypeSpec}");
            }
            sb.AppendLine(");");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"-- Could not read {name}:\n-- {ex.Message}";
        }
    }
}
