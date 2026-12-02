using System;

namespace PipelineManagerV2.Models;

/// <summary>
/// One row of the lakehouse control table (dbo._PipelineTable_Lakehouse): a table's membership in a lakehouse
/// pipeline plus the objects that pipeline touches, named by location:
///  - Dms02*     : the on-prem VVG_Bronze source extract procs (staging schema, 3-part).
///  - Lakehouse* : the Fabric lakehouse staging/bronze/silver Delta tables + the per-table Spark notebook.
/// The medallion ends at silver (no gold); the merges live inside the notebook. PipelineName comes from the parent
/// _Pipeline_Lakehouse via join; BronzeTableName from the shared _ExcedeETLTable catalog (by TableId).
/// </summary>
public sealed class PipelineTableLakehouse : ObservableObject
{
    private int _pipelineTableId;
    private int _pipelineId;
    private int _tableId;
    private string _pipelineName = "";
    private string _bronzeTableName = "";
    private int _groupSeq;
    private string _dms02LoadProc = "";
    private string _dms02GetChangesProc = "";
    private string _lakehouseStagingTable = "";
    private string _lakehouseBronzeTable = "";
    private string _lakehouseSilverTable = "";
    private string _notebookName = "";
    private string _notebookId = "";

    public int PipelineTableId { get => _pipelineTableId; set => SetField(ref _pipelineTableId, value); }
    public int PipelineId { get => _pipelineId; set => SetField(ref _pipelineId, value); }
    public int TableId { get => _tableId; set => SetField(ref _tableId, value); }
    public string PipelineName { get => _pipelineName; set => SetField(ref _pipelineName, value); }
    public string BronzeTableName { get => _bronzeTableName; set => SetField(ref _bronzeTableName, value); }
    public int GroupSeq { get => _groupSeq; set => SetField(ref _groupSeq, value); }

    public string Dms02LoadProc { get => _dms02LoadProc; set => SetField(ref _dms02LoadProc, value); }
    public string Dms02GetChangesProc { get => _dms02GetChangesProc; set => SetField(ref _dms02GetChangesProc, value); }
    public string LakehouseStagingTable { get => _lakehouseStagingTable; set => SetField(ref _lakehouseStagingTable, value); }
    public string LakehouseBronzeTable { get => _lakehouseBronzeTable; set => SetField(ref _lakehouseBronzeTable, value); }
    public string LakehouseSilverTable { get => _lakehouseSilverTable; set => SetField(ref _lakehouseSilverTable, value); }
    public string NotebookName { get => _notebookName; set => SetField(ref _notebookName, value); }

    /// <summary>_PipelineTable_Lakehouse.NotebookId -- the Fabric notebook GUID. The pipeline Notebook activity binds by id, not name, so it's stored here per table. Workspace-specific: re-populate on copy to another workspace.</summary>
    public string NotebookId { get => _notebookId; set => SetField(ref _notebookId, value); }

    private bool _manuallyEdited;
    private string? _manualEditNote;

    /// <summary>_PipelineTable_Lakehouse.ManuallyEdited -- user-set: the deployed artifacts were hand-edited outside the tool (which can't detect it).</summary>
    public bool ManuallyEdited { get => _manuallyEdited; set => SetField(ref _manuallyEdited, value); }

    /// <summary>_PipelineTable_Lakehouse.ManualEditNote -- the human "why" for the manual edit; surfaced in the select-time banner.</summary>
    public string? ManualEditNote { get => _manualEditNote; set => SetField(ref _manualEditNote, value); }
}
