using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PipelineManager.Configuration;
using PipelineManager.Data;
using PipelineManager.Models;
using PipelineManager.Services;

namespace PipelineManager;

/// <summary>
/// Read-only, in-app browser for the generated-SQL repo. A collapsible directory tree (layer subfolders in medallion
/// order) on the left; a side-by-side diff on the right, under a sticky header. Three view modes:
///  - Committed history: each file's most recent commit (parent vs commit).
///  - Working changes:    uncommitted file-on-disk vs HEAD -- the pre-commit review.
///  - Deployed (DB):      git (committed) vs the live database object -- OBJECT_DEFINITION for a module (verbatim,
///                        comments included), or the live columns poured into the git file's layout for a table.
/// Non-modal, so it can stay open beside the medallion surface.
/// </summary>
public partial class GitHistoryWindow : Window
{
    private enum ViewMode { History, Working, Deployed }

    private readonly string _repo;
    private readonly string? _focusPath;   // when set, the tree opens pre-selected to this repo-relative file
    private readonly GitService _git = new();
    private double _treeWidth = 320;
    private ViewMode _viewMode = ViewMode.History;

    // Medallion pipeline order for the per-table layer subfolders, so the tree reads DMS02 -> SQL DB bronze -> silver ->
    // gold rather than alphabetical -- without embedding numbers in the folder names.
    private static readonly Dictionary<string, int> LayerOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VVG_Bronze"] = 1,
        ["SQLDB_Bronze"] = 2,
        ["SQLDB_Silver"] = 3,
        ["Warehouse_Gold"] = 4,
    };

    public GitHistoryWindow(string repoFolder, string? focusPath = null)
    {
        InitializeComponent();
        _repo = repoFolder ?? "";
        _focusPath = focusPath;
        RepoPathText.Text = _repo;
        Loaded += async (_, _) => await LoadTreeAsync();
    }

    private async Task LoadTreeAsync()
    {
        DiffView.OldText = "";
        DiffView.NewText = "";
        FileHeaderText.Text = PromptForMode();
        StatusText.Text = "Loading…";
        try
        {
            IReadOnlyList<string> files;
            if (_viewMode == ViewMode.Working)
            {
                // Uncommitted files (anything git status reports as changed vs HEAD/index) -- the review-before-commit set.
                var status = await _git.GetStatusAsync(_repo);
                files = status.Changes.Select(c => c.Path).Distinct().ToList();
                StatusText.Text = files.Count == 0 ? "No uncommitted changes." : $"{files.Count} uncommitted file(s).";
            }
            else
            {
                files = await _git.ListFilesAsync(_repo);
                StatusText.Text = files.Count == 0 ? "No tracked files." : $"{files.Count} file(s).";
            }
            FileTree.ItemsSource = BuildTree(files);
            SelectInitial();
            if (files.Count == 0)
            {
                FileHeaderText.Text = _viewMode == ViewMode.Working ? "No uncommitted changes" : "Nothing to show";
                ShowMessage(EmptyViewMessage());
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Load failed: " + ex.Message;
        }
    }

    private string PromptForMode() => _viewMode switch
    {
        ViewMode.Working => "Select an uncommitted file.",
        ViewMode.Deployed => "Select an object to compare git against the database.",
        _ => "Select a file to see its latest change."
    };

    // Replaces the diff with a plain explanatory message (for empty / no-difference states); ShowDiffPane restores it.
    private void ShowMessage(string message)
    {
        DiffView.Visibility = Visibility.Collapsed;
        EmptyMessage.Text = message;
        EmptyMessage.Visibility = Visibility.Visible;
    }

    private void ShowDiffPane()
    {
        EmptyMessage.Visibility = Visibility.Collapsed;
        DiffView.Visibility = Visibility.Visible;
    }

    // A spinner over the diff pane while a file's text is fetched -- the Deployed view reads OBJECT_DEFINITION / columns
    // from the database, which can lag on Fabric connections.
    private void ShowBusy()
    {
        BusyText.Text = _viewMode == ViewMode.Deployed ? "Reading from the database…" : "Loading…";
        BusyOverlay.Visibility = Visibility.Visible;
    }

    private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

    // Shown when the view has no files at all. Working changes only exist after Write to Repo, so spell that out.
    private string EmptyViewMessage() => _viewMode switch
    {
        ViewMode.Working =>
            "No uncommitted changes.\n\n" +
            "This view shows files written to the repo but not yet committed — where you review a change before Commit.\n\n" +
            "Generating SQL does NOT write anything to the repo. You have to click \"Write to Repo\" on a table first; " +
            "then its files appear here to compare against the last commit.",
        ViewMode.Deployed =>
            "No committed files yet to compare against the database.\n\n" +
            "Write to Repo and Commit a table first, then pick an object here to diff git against the live database.",
        _ =>
            "No commit history yet.\n\n" +
            "Write to Repo and Commit a table first; its commits then show up here."
    };

    // Shown when a selected file's two sides are identical.
    private string NoDiffMessage() => _viewMode switch
    {
        ViewMode.Working => "No differences — this file matches the last committed version.",
        ViewMode.Deployed => "No differences — the committed definition matches the live database.",
        _ => "No differences in this change."
    };

    // Groups the flat `git ls-files` paths into a folder tree, then orders each level (layer folders in pipeline order).
    private static ObservableCollection<RepoTreeNode> BuildTree(IReadOnlyList<string> paths)
    {
        var rootChildren = new ObservableCollection<RepoTreeNode>();
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            var children = rootChildren;
            var soFar = "";
            for (var i = 0; i < parts.Length; i++)
            {
                var isLast = i == parts.Length - 1;
                soFar = soFar.Length == 0 ? parts[i] : soFar + "/" + parts[i];
                var existing = children.FirstOrDefault(c => c.Name == parts[i] && c.IsFile == isLast);
                if (existing is null)
                {
                    existing = new RepoTreeNode
                    {
                        Name = parts[i],
                        Path = isLast ? soFar : null,
                        OrderRank = LayerOrder.TryGetValue(parts[i], out var rank) ? rank : 0
                    };
                    children.Add(existing);
                }
                if (!isLast)
                {
                    children = existing.Children;
                }
            }
        }
        SortNodes(rootChildren);
        return rootChildren;
    }

    // Orders a level by (OrderRank, Name): pipeline-ranked layer folders fall into medallion order; everything else
    // (tables, files, the generation.json) stays alphabetical.
    private static void SortNodes(ObservableCollection<RepoTreeNode> nodes)
    {
        var sorted = nodes.OrderBy(n => n.OrderRank).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
        nodes.Clear();
        foreach (var node in sorted)
        {
            nodes.Add(node);
            SortNodes(node.Children);
        }
    }

    private async void FileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        DiffView.OldText = "";
        DiffView.NewText = "";
        if (e.NewValue is not RepoTreeNode node || !node.IsFile)
        {
            FileHeaderText.Text = e.NewValue is RepoTreeNode folder ? folder.Name : PromptForMode();
            return;
        }

        ShowDiffPane();
        ShowBusy();
        try
        {
            switch (_viewMode)
            {
                case ViewMode.Working: await ShowWorkingAsync(node); break;
                case ViewMode.Deployed: await ShowDeployedAsync(node); break;
                default: await ShowHistoryAsync(node); break;
            }

            // Both sides identical -> nothing to compare; say so rather than showing a blank, unmarked diff.
            if (DiffView.OldText == DiffView.NewText)
            {
                ShowMessage(NoDiffMessage());
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Diff failed: " + ex.Message;
        }
        finally
        {
            HideBusy();
        }
    }

    // Committed history: the file's most recent change (its last commit's parent vs that commit).
    private async Task ShowHistoryAsync(RepoTreeNode node)
    {
        var hash = await _git.LastCommitForFileAsync(_repo, node.Path!);
        if (string.IsNullOrEmpty(hash))
        {
            var full = Path.Combine(_repo, node.Path!.Replace('/', Path.DirectorySeparatorChar));
            DiffView.NewText = File.Exists(full) ? await File.ReadAllTextAsync(full) : "";
            FileHeaderText.Text = $"{node.Path}  —  not committed yet";
            StatusText.Text = "";
            return;
        }

        var shortHash = hash[..Math.Min(7, hash.Length)];
        DiffView.OldText = await _git.ShowAsync(_repo, $"{hash}^:{node.Path}");
        DiffView.NewText = await _git.ShowAsync(_repo, $"{hash}:{node.Path}");
        FileHeaderText.Text = $"{node.Path}  —  last changed in {shortHash}";
        StatusText.Text = "";
    }

    // Working changes: the file on disk (uncommitted) vs HEAD -- the pending change to review before committing.
    private async Task ShowWorkingAsync(RepoTreeNode node)
    {
        var working = Path.Combine(_repo, node.Path!.Replace('/', Path.DirectorySeparatorChar));
        DiffView.OldText = await _git.ShowAsync(_repo, $"HEAD:{node.Path}");   // empty when the file is new
        DiffView.NewText = File.Exists(working) ? await File.ReadAllTextAsync(working) : "";
        FileHeaderText.Text = $"{node.Path}  —  uncommitted change";
        StatusText.Text = "";
    }

    // Deployed (DB): git (committed) vs the live object. A module (proc/view/fn) comes back verbatim from
    // OBJECT_DEFINITION (comments and all); a table is rendered by pouring the live column types into the git file's
    // own layout, so the diff shows only real schema drift. Left = git, right = database.
    private async Task ShowDeployedAsync(RepoTreeNode node)
    {
        var gitText = await _git.ShowAsync(_repo, $"HEAD:{node.Path}");
        DiffView.OldText = gitText;

        // Expect sql/<table>/<layer>/<schema>.<object>.sql -- anything else (README, generation.json) has no DB object.
        var parts = node.Path!.Split('/');
        if (parts.Length < 4 || !parts[0].Equals("sql", StringComparison.OrdinalIgnoreCase))
        {
            DiffView.NewText = "-- (not a generated database object)";
            FileHeaderText.Text = $"{node.Path}  —  not a DB object";
            StatusText.Text = "";
            return;
        }

        var layer = parts[2];
        var conn = ConnForLayer(layer);
        if (string.IsNullOrWhiteSpace(conn))
        {
            DiffView.NewText = $"-- (no connection configured for {layer} — set it in Settings)";
            FileHeaderText.Text = $"{node.Path}  —  git  vs  {layer} (no connection)";
            StatusText.Text = "";
            return;
        }

        var db = new PipelineRepository(conn);

        // A .columns.json manifest: compare the committed column list against the live table's columns (both ordered
        // column lists). Strip ".columns.json" for the table name -- not Path.GetFileNameWithoutExtension, which drops only
        // ".json" and would look up a nonexistent "<schema>.<object>.columns".
        var fileName = parts[^1];
        if (fileName.EndsWith(".columns.json", StringComparison.OrdinalIgnoreCase))
        {
            var tableName = fileName[..^".columns.json".Length];
            StatusText.Text = $"Reading {tableName} from the database…";
            var liveCols = await db.GetDeployedTableColumnsAsync(tableName);
            DiffView.OldText = SchemaCompare.DeployedColumnLines(ParseColumnsJson(gitText));
            DiffView.NewText = liveCols.Count == 0
                ? "-- (table not found in the database)"
                : SchemaCompare.DeployedColumnLines(liveCols);
            FileHeaderText.Text = $"{node.Path}  —  committed columns vs {layer} (live columns)";
            StatusText.Text = "";
            return;
        }

        var objectName = Path.GetFileNameWithoutExtension(node.Path);   // "schema.object"
        StatusText.Text = $"Reading {objectName} from the database…";

        var module = await db.GetModuleDefinitionAsync(objectName);
        if (!string.IsNullOrWhiteSpace(module))
        {
            // Module: the database stores the exact CREATE text -> compare full text.
            DiffView.NewText = module;
            FileHeaderText.Text = $"{node.Path}  —  git (committed)  vs  deployed in {layer}";
        }
        else
        {
            // Table: the database keeps no DDL/comments, only columns -> compare COLUMNS only on BOTH sides (honest).
            var columns = await db.GetDeployedTableColumnsAsync(objectName);
            DiffView.OldText = SchemaCompare.ColumnLinesOnly(gitText);
            DiffView.NewText = columns.Count == 0
                ? "-- (table not found in the database)"
                : SchemaCompare.DeployedColumnLines(columns);
            FileHeaderText.Text = $"{node.Path}  —  git vs {layer} (columns only — the database stores no DDL/comments)";
        }
        StatusText.Text = "";
    }

    // Deserializes a committed .columns.json manifest back into ordered columns (the same shape the database returns),
    // tolerating an empty/malformed file rather than throwing.
    private static IReadOnlyList<DeployedColumn> ParseColumnsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<DeployedColumn>();
        }
        try
        {
            return JsonSerializer.Deserialize<List<DeployedColumn>>(json) ?? new List<DeployedColumn>();
        }
        catch (JsonException)
        {
            return new List<DeployedColumn>();
        }
    }

    // The engine connection for a layer folder (connections are the app's; keyed by which database the layer lives in).
    private static string ConnForLayer(string layer) => layer switch
    {
        "VVG_Bronze" => AppSettings.Current.ConnectionString,
        "SQLDB_Bronze" => AppSettings.Current.FabricSqlDbConnectionString,
        "SQLDB_Silver" => AppSettings.Current.FabricSqlDbConnectionString,
        "Warehouse_Gold" => AppSettings.Current.GoldWarehouseConnectionString,
        _ => ""
    };

    // Collapses / restores the repository tree so the diff can use the full width.
    private void ToggleTree_Click(object sender, RoutedEventArgs e)
    {
        if (TreeColumn.Width.Value > 0)
        {
            _treeWidth = TreeColumn.Width.Value;
            TreeColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            TreePanel.Visibility = Visibility.Collapsed;
            TreeSplitter.Visibility = Visibility.Collapsed;
            ToggleTreeButton.Content = "▶ Show tree";
        }
        else
        {
            TreeColumn.Width = new GridLength(_treeWidth);
            SplitterColumn.Width = new GridLength(4);
            TreePanel.Visibility = Visibility.Visible;
            TreeSplitter.Visibility = Visibility.Visible;
            ToggleTreeButton.Content = "◀ Hide tree";
        }
    }

    private async void ViewMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)   // ignore the selection that fires during InitializeComponent (before _repo is set)
        {
            return;
        }

        _viewMode = (ViewMode)Math.Max(0, ViewModeCombo.SelectedIndex);
        await LoadTreeAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadTreeAsync();

    // After a tree (re)loads, show a diff straight away instead of a blank pane: jump to the requested focus file if one
    // was given and is present, otherwise the first file in the tree. Only a folder being selected leaves the panes blank.
    private void SelectInitial()
    {
        var nodes = FileTree.ItemsSource as IEnumerable<RepoTreeNode>;
        var target = (string.IsNullOrEmpty(_focusPath) ? null : FindNode(nodes, _focusPath)) ?? FirstFileNode(nodes);
        if (target is null)
        {
            FileHeaderText.Text = PromptForMode();
            return;
        }

        // Defer until the TreeView has generated its containers (all levels expand by default).
        Dispatcher.BeginInvoke(new Action(() => TrySelectNode(FileTree, target)),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // The first file node, depth-first in display order -- what the view opens on when nothing specific is focused.
    private static RepoTreeNode? FirstFileNode(IEnumerable<RepoTreeNode>? nodes)
    {
        if (nodes is null)
        {
            return null;
        }
        foreach (var node in nodes)
        {
            if (node.IsFile)
            {
                return node;
            }
            var found = FirstFileNode(node.Children);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static RepoTreeNode? FindNode(IEnumerable<RepoTreeNode>? nodes, string path)
    {
        if (nodes is null)
        {
            return null;
        }
        foreach (var node in nodes)
        {
            if (node.IsFile && string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
            var found = FindNode(node.Children, path);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    // Walks the generated TreeView containers to the target node, expanding ancestors, and selects it (which fires the
    // diff). Returns true once selected.
    private static bool TrySelectNode(ItemsControl parent, RepoTreeNode target)
    {
        foreach (RepoTreeNode node in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem container)
            {
                continue;
            }
            if (ReferenceEquals(node, target))
            {
                container.IsSelected = true;
                container.BringIntoView();
                return true;
            }
            if (node.Children.Count > 0)
            {
                container.IsExpanded = true;
                container.UpdateLayout();
                if (TrySelectNode(container, target))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

/// <summary>A node in the repo directory tree: a folder (Path null, has Children) or a file (Path = repo-relative).
/// <see cref="OrderRank"/> gives layer folders their medallion pipeline order; everything else is 0 (alphabetical).</summary>
public sealed class RepoTreeNode
{
    public string Name { get; init; } = "";
    public string? Path { get; init; }
    public bool IsFile => Path is not null;
    public string NameWeight => IsFile ? "Normal" : "Bold";
    public bool IsExpanded { get; set; } = true;
    public int OrderRank { get; init; }
    public ObservableCollection<RepoTreeNode> Children { get; } = new();
}
