using System.Collections.ObjectModel;

namespace PipelineManagerV2.Models;

/// <summary>The kind of a navigator tree node — drives which detail editor loads on selection.</summary>
public enum ShellNodeKind { Pipeline, Table, Columns, LoadConfig, Stage, ParentDate, Clustering, Deploy, Release }

/// <summary>
/// One node in the tree-navigator shell (preview): a pipeline, a table, or one of a table's editable aspects. Selecting a
/// node loads its editor in the detail host. Leaf aspects (Columns, a Stage, Parent-date, …) carry the table (and stage)
/// they act on. This is view-model only — no persistence.
/// </summary>
public sealed class ShellNode : ObservableObject
{
    public ShellNode(ShellNodeKind kind, string title)
    {
        Kind = kind;
        _title = title;
    }

    public ShellNodeKind Kind { get; }

    private string _title;
    public string Title { get => _title; set => SetField(ref _title, value); }

    /// <summary>The Excede/base table this node acts on (null for a pipeline node).</summary>
    public string? TableName { get; set; }

    /// <summary>The pipeline this node represents — set only on a Pipeline node; drives the edit/delete management panel.</summary>
    public Pipeline? Pipeline { get; set; }

    /// <summary>The control-table membership row for a Table node — carries PipelineTableId (Remove) and the lock state
    /// (ManuallyEdited / ManualEditNote). Null for non-table nodes.</summary>
    public PipelineTableLakehouse? TableRow { get; set; }

    /// <summary>The stage (Dev/Test/Prod) for a Stage node; null otherwise.</summary>
    public string? Stage { get; set; }

    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set => SetField(ref _isExpanded, value); }

    public ObservableCollection<ShellNode> Children { get; } = new();
}
