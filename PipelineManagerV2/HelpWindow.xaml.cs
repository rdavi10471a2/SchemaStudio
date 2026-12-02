using System.Collections.Generic;
using System.Windows;
using PipelineManagerV2.Models;

namespace PipelineManagerV2;

/// <summary>
/// In-app help, indexed App ▸ Screen ▸ Section in a navigator tree that mirrors the main window. Opened from
/// System ▸ Help… (overview) and from the per-screen "?" button (jumps to that screen's node). Content is static.
/// </summary>
public partial class HelpWindow : Window
{
    private sealed class HelpNode : ObservableObject
    {
        public string Key { get; init; } = "";
        public string Title { get; init; } = "";
        public string Body { get; init; } = "";
        public HelpNode? Parent { get; set; }
        public List<HelpNode> Children { get; } = new();

        private bool _expanded;
        public bool IsExpanded { get => _expanded; set => SetField(ref _expanded, value); }

        private bool _selected;
        public bool IsSelected { get => _selected; set => SetField(ref _selected, value); }
    }

    public HelpWindow(string? sectionKey = null)
    {
        InitializeComponent();
        var roots = BuildTree();
        roots[0].IsExpanded = true;
        var target = (sectionKey is not null ? FindAndReveal(roots, sectionKey) : null) ?? roots[0];
        target.IsSelected = true;
        ShowNode(target);
        Nav.ItemsSource = roots;   // assign last so the first render already reflects the expand/select
    }

    private void Nav_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is HelpNode node)
        {
            ShowNode(node);
        }
    }

    private void ShowNode(HelpNode node)
    {
        var crumbs = new List<string>();
        for (var p = node.Parent; p is not null; p = p.Parent)
        {
            crumbs.Insert(0, p.Title);
        }
        SectionBreadcrumb.Text = crumbs.Count == 0 ? "" : string.Join("  ▸  ", crumbs);
        SectionTitle.Text = node.Title;
        SectionBody.Text = node.Body;
    }

    // Finds a node by key and expands its ancestors so its tree container is realized + selectable.
    private static HelpNode? FindAndReveal(IEnumerable<HelpNode> nodes, string key)
    {
        foreach (var n in nodes)
        {
            if (n.Key == key)
            {
                return n;
            }
            var hit = FindAndReveal(n.Children, key);
            if (hit is not null)
            {
                n.IsExpanded = true;
                return hit;
            }
        }
        return null;
    }

    private static List<HelpNode> BuildTree()
    {
        HelpNode N(string key, string title, string body, params HelpNode[] children)
        {
            var node = new HelpNode { Key = key, Title = title, Body = body };
            foreach (var c in children)
            {
                c.Parent = node;
                node.Children.Add(c);
            }
            return node;
        }

        return new List<HelpNode>
        {
            N("overview", "Pipeline Manager V2", Overview,
                N("navigator", "The navigator", Navigator),
                N("promotion", "Promotion workflow (Dev → Test → Prod)", Promotion),
                N("pipelines", "Pipelines", Pipelines),
                N("tables", "Tables", Tables,
                    N("lock", "Lock & hand-edited notebooks", Lock),
                    N("remove", "Remove from pipeline", Remove),
                    N("resolvenb", "Resolve notebook GUIDs", ResolveNb),
                    N("deploywh", "Deploy warehouse DDL to a stage", DeployWh)),
                N("columns", "Columns", Columns),
                N("loadconfig", "Load config (per stage)", LoadConfig),
                N("datewindow", "Date window & clustering", DateWindow),
                N("cicdtargets", "Settings: CI-CD per-stage targets", CicdTargets),
                N("deploy", "Deploy / CI-CD", Deploy,
                    N("generate", "Generate & preview", Generate),
                    N("publish", "Commit / Push / Deploy", Publish),
                    N("deployrepo", "Deploy notebook from repo", DeployRepo),
                    N("verify", "Open deployed notebook", Verify)),
                N("release", "Release (test/prod)", Release),
                N("concepts", "Concepts", Concepts,
                    N("sourceoftruth", "Source of truth & deployment", SourceOfTruth),
                    N("fabric", "Fabric notebooks & co-editing", Fabric),
                    N("savemodel", "Where config is saved", SaveModel)))
        };
    }

    // ---- content (verified against the code) ----

    private const string Overview =
        "Generates and deploys the Fabric medallion for Excede source tables:\n\n"
        + "Excede → DMS02 bronze (VVG_Bronze, on-prem SQL MI) → lakehouse bronze/silver (a Spark notebook) → "
        + "gold warehouse (Fabric Warehouse).\n\n"
        + "Everything is generated deterministically from a control database and a git repo of generated code. The repo is the "
        + "source of truth; the database and Fabric are deployed FROM it.\n\n"
        + "This help is indexed App ▸ Screen ▸ Section — the tree on the left mirrors the app's own navigator (pipelines → "
        + "tables → each table's aspect nodes).";

    private const string Navigator =
        "The app is a navigator tree on the left and a detail pane on the right.\n\n"
        + "• Tree — pipelines contain tables; each table expands to its aspect nodes: Columns, Load config, Date window, "
        + "Clustering, Deploy / CI-CD, Release.\n"
        + "• Selecting a node loads its editor on the right.\n"
        + "• The ? button at the top-right of any screen opens help for that screen.\n"
        + "• System menu — Tables by pipeline (reverse view), Settings (connections), Help.\n"
        + "• 🔒 next to a table name means its notebook is locked (hand-managed).";

    private const string Pipelines =
        "A pipeline is a named group of tables processed together (dbo._Pipeline_Lakehouse).\n\n"
        + "• New pipeline… — create one (name + workspace).\n"
        + "• Select a pipeline node → Edit… (rename / change workspace / enabled) or Delete… (allowed only when it has no tables).\n\n"
        + "These are control-table edits only — no database tables or Fabric items are touched.\n\n"
        + "Add tables with the \"Add a table\" box: pick the pipeline + an Excede table → Add table. That writes a control-table "
        + "row; it does NOT create a Fabric notebook (code is generated and deployed from the table's Deploy / CI-CD node).";

    private const string Tables =
        "Select a table node to manage it. A table carries its config (Columns, Load config, Date window, Clustering) and is "
        + "generated + deployed from its Deploy / CI-CD node.\n\n"
        + "Table-panel actions (detailed in the sections below): Lock/Unlock, Remove from pipeline, Resolve notebook GUIDs "
        + "(fill each stage's notebook id by name), and Deploy warehouse DDL to a stage (push the warehouse objects to Test/Prod).";

    private const string Lock =
        "Lock… / Unlock marks the table's notebook as hand-managed.\n\n"
        + "• A locked table shows 🔒 in the tree. Publish does NOT regenerate or overwrite its notebook — it still deploys the "
        + "SQL, but leaves the notebook alone.\n"
        + "• Use it when you hand-edit the notebook (things the generator can't express): Lock → edit the committed .ipynb in "
        + "VS Code → commit → push it with \"Deploy notebook from repo\" on the Deploy node.\n"
        + "• Locking asks for a reason (shown on the table panel). Unlock to hand the notebook back to the generator.";

    private const string Remove =
        "Remove from pipeline removes ONLY the control-table entry — the table stops being processed and leaves the pipeline.\n\n"
        + "The DEPLOYED items are LEFT in place: the Fabric notebook, the lakehouse tables/data, and the DMS02 + warehouse SQL "
        + "(the tool can't clean those up safely). If you re-add the table later, Generate detects the existing items (✓) and "
        + "the repo still holds the code.";

    private const string Columns =
        "Choose which source columns flow into silver/gold. Unchecked columns are commented out in the generated notebook and "
        + "excluded downstream.\n\n"
        + "Defaults on first load: binary/LOB columns are excluded (kept in bronze only); sensitive columns (per the Excede "
        + "dictionary) and name-rule matches are excluded; everything else is included.\n\n"
        + "Edits are held in-app (session) — navigating away never loses them and never writes to the database. They are "
        + "committed to the control database when you Publish on the Deploy / CI-CD node. Generate reads your session choices, "
        + "so a preview reflects unsaved edits.";

    private const string LoadConfig =
        "Per-stage run settings for the table (dbo._ExcedeETLTableStage) — one row per environment (Dev / Test / Prod): "
        + "Enabled, All time, and From date. The pipeline reads these at run time to decide whether to process the table and "
        + "what date window to load.\n\n"
        + "Edits are held in-app (session); click \"Save stages\" to write them to the control database. This is separate from "
        + "the column / date-window config (which commits on Publish).";

    private const string DateWindow =
        "Date window & Clustering control how the table is loaded and stored (dbo._ExcedeETLTable).\n\n"
        + "• Date window — the date column used for incremental loads. A date-less child table can window via a parent join "
        + "(child key → parent key, using the parent's date column). \"(none — full table)\" loads the whole table every run "
        + "(lookups / static tables).\n"
        + "• Clustering — how the lakehouse bronze/silver tables are physically organized (e.g. by period).\n\n"
        + "Edits are held in-app (session) and written to the control database on Publish (Deploy / CI-CD) or an explicit Save "
        + "here; Generate reflects unsaved choices.";

    private const string Deploy =
        "Deploy / CI-CD generates and deploys everything for the table. DEV is disposable, so Publish always runs in full; "
        + "test/prod are promoted via the Release node + the Fabric deployment pipeline.\n\n"
        + "The actions — Generate & preview, Publish to DEV, Deploy notebook from repo, Verify in incognito — are detailed in "
        + "the sections below.";

    private const string Generate =
        "Generate & preview builds every object's code from the table's saved config and shows it as read-only tabs, badged "
        + "✓ exists in DEV · ✗ missing. Nothing is deployed — it's a preview of exactly what Publish will push.";

    private const string Publish =
        "Commit / Push / Deploy is the one deploy: regenerate from current selections → show the diff → deploy the notebook (overwrite) "
        + "→ DROP+CREATE all SQL (DMS02 + warehouse) → commit the generated code to the repo.\n\n"
        + "If the table is LOCKED, Publish deploys only the SQL and leaves the notebook alone (manage it with Deploy notebook "
        + "from repo). Config edits (Columns, Date window, Clustering) are written to the control database at this point.";

    private const string DeployRepo =
        "Deploy notebook from repo pushes the COMMITTED notebook (.ipynb) from the git repo to DEV as-is — no regenerate. "
        + "It's the path for a locked / hand-edited notebook: edit it in VS Code, commit, then deploy it here. It shows a diff "
        + "(live DEV → repo version) first, then deploys to the notebook's stored GUID.";

    private const string Verify =
        "Open deployed notebook opens the DEV notebook in a fresh incognito browser window. A fresh (uncached) session is the only "
        + "reliable way to see what actually landed in Fabric — the normal editor can show a stale, cached view. You sign in "
        + "there; the tool never handles your credentials.";

    private const string Release =
        "Release (test/prod) is READ-ONLY: the COMMITTED (git HEAD) scripts you run yourself to promote a table to TEST / PROD.\n\n"
        + "DMS02 is shared across environments (apply once in DEV), so it is omitted here. Shown: the gold-warehouse objects "
        + "(applied from git per environment — the one hands-on promotion step), a lakehouse DROP block (copy-to-run, since the "
        + "app has no lakehouse connection), and the committed notebook (promoted by the Fabric deployment pipeline; shown for "
        + "reference).\n\n"
        + "It always reads the latest commit and warns when the working copy has uncommitted changes, so a stale script is "
        + "never promoted.";

    private const string Promotion =
        "The end-to-end flow for one table, in the order you actually do it.\n\n"
        + "PHASE 1 — AUTHOR (Dev), per table (the tree aspect nodes):\n"
        + "1. Add the table to a pipeline (\"Add a table\").\n"
        + "2. Columns — choose the included columns.\n"
        + "3. Date window / Clustering / Load config — set the load window + per-stage run flags.\n"
        + "4. Deploy / CI-CD — Generate & preview → apply to DEV → run the Dev pipeline → verify gold.\n"
        + "5. Commit / Push — source-control the generated code.\n\n"
        + "PHASE 2 — ENVIRONMENT SETUP (once per stage), Settings ▸ CI-CD:\n"
        + "• For each stage, type the Workspace name → Fill from name (resolves the lakehouse/warehouse ids + endpoint) → "
        + "Save. Verify names to confirm. You do this once per environment, not per table.\n\n"
        + "PHASE 3 — PROMOTE to a stage (Test, then Prod), per table:\n"
        + "1. Fabric deployment pipeline — promote the items (notebook, data pipeline, lakehouse + warehouse shells) Dev → the stage.\n"
        + "2. Table panel ▸ Resolve notebook GUIDs — fills each stage's notebook id by name.\n"
        + "3. Table panel ▸ Deploy warehouse DDL → <stage> — pushes the warehouse tables + procs to that stage.\n"
        + "4. Set the stage workspace's @Stage active value set, run the pipeline, and verify.\n\n"
        + "WHY it splits this way: deployment pipelines reliably MOVE items, but NOT lakehouse tables (the notebook builds those "
        + "at runtime) or — reliably — warehouse DDL (the app pushes those). So the app owns generation + the DDL / notebook-id "
        + "wiring; the deployment pipeline owns item promotion. Data is never carried — each stage loads its own on a run.";

    private const string CicdTargets =
        "Settings ▸ CI-CD (per stage) holds each stage's Fabric targets (dbo._Stage): Workspace, Workspace Id, Lakehouse Id, "
        + "Warehouse Id, Warehouse Endpoint. The promoted pipeline's Lookup joins _Stage on StageCode = @Stage, so every table "
        + "row carries that stage's ids and the Copy/Script connections resolve them via @item().\n\n"
        + "• Fill from name — type the Workspace name, and it resolves the workspace id, then the lakehouse + warehouse (by their "
        + "configured names) in that workspace, filling every id + the endpoint. No GUID typing. Save to persist.\n"
        + "• Verify names — reads the stored GUIDs back to their Fabric display names and checks the warehouse endpoint, so you "
        + "can confirm a row points where you think — Fabric's own UI won't show the workspace, especially on a SQL endpoint.\n"
        + "• Open workspace / lakehouse / warehouse — opens the selected row's item in the browser.\n\n"
        + "Set up once per environment. Workspace name/id are reference (the pipeline uses @pipeline().DataFactory for the "
        + "current workspace); Lakehouse Id, Warehouse Id and Warehouse Endpoint are what the connections actually use.";

    private const string ResolveNb =
        "Resolve notebook GUIDs (table panel) fills each stage's notebook id for this table (dbo._ExcedeETLTableStage.NotebookId) "
        + "by looking up nb_<table>_Lakehouse BY NAME in each stage's workspace.\n\n"
        + "Needed because the deployment pipeline gives each stage's notebook its OWN GUID, while the shared control table only "
        + "knows Dev's. Resolving by name fills the stage-correct id so the promoted pipeline runs that stage's notebook. "
        + "Requires the stage Workspace Ids (Settings ▸ CI-CD) and the notebook to already exist in each workspace.";

    private const string DeployWh =
        "Deploy warehouse DDL → <stage> (table panel) generates this table's warehouse SQL (staging table + gold table + "
        + "MergeWH proc) and applies it to the chosen stage's warehouse, using that stage's endpoint (the Dev gold connection "
        + "with its Data Source swapped to the stage).\n\n"
        + "It is DROP + CREATE — the tables are recreated (data reloads on the next run). Use it because the Fabric deployment "
        + "pipeline does NOT reliably carry warehouse tables/procs to a stage; this pushes the exact generated objects "
        + "deterministically. The warehouse ITEM must already exist in the stage (created by the deployment pipeline).";

    private const string Concepts =
        "Cross-cutting ideas that apply across the screens. See the sections below.";

    private const string SourceOfTruth =
        "The git repo of generated code (one folder per table: DMS02 SQL, the notebook, gold-warehouse SQL) is the source of "
        + "truth. The tool generates → shows the diff → commits, and the database and Fabric are deployed FROM the committed "
        + "version.\n\n"
        + "Generated DDL uses DROP…CREATE, so applying it is deterministic and re-runnable; the medallion data is derived (a "
        + "run rebuilds it), so a drop is a rebuild, not data loss. Rollback is git.";

    private const string Fabric =
        "Fabric notebooks are collaborative, autosaving items. Any open browser session on the workspace can autosave its "
        + "(stale) copy over an API deploy — the \"Saved version vs Your version\" conflict.\n\n"
        + "So: deploy with NO Fabric notebook tab open, and verify through the API (the Publish \"verified\" line, or the "
        + "Verify-in-incognito button) rather than the browser editor — the editor's cached view is unreliable by design.\n\n"
        + "The tool deploys to the notebook's stored GUID (the control table's NotebookId), never by name, so it always "
        + "targets the exact item you run.";

    private const string SaveModel =
        "Where your edits are saved:\n\n"
        + "• Columns, Date window, Clustering — held in-app (session) and written to the control database when you PUBLISH on "
        + "the Deploy node (or an explicit Save). Navigating between nodes never loses them and never writes to the DB.\n"
        + "• Load config (per stage) — held in session, written by its own \"Save stages\" button.\n"
        + "• Lock/Unlock and Remove — immediate control-table writes (no Publish needed).\n\n"
        + "Generate / preview always reflects your unsaved session choices.";
}
