using System;

namespace PipelineManager.Models;

/// <summary>
/// One row of the Fabric SQL DB control table (dbo._PipelineTable_FSQL): a bronze table's membership in an FSQL
/// pipeline plus the fully-qualified (3-part) objects that pipeline touches, named by location:
///  - Dms02* : the on-prem VVG_Bronze source extract procs (staging schema).
///  - Sql*   : the Fabric SQL DB bronze (staging table, bronze table, merge) and silver (merge) objects.
/// PipelineName is read from the parent _Pipeline_FSQL via join; the child row stores PipelineId.
/// </summary>
public sealed class PipelineTableFsql : ObservableObject
{
    private int _pipelineTableId;
    private int _pipelineId;
    private int _tableId;
    private string _pipelineName = "";
    private string _bronzeTableName = "";
    private int _groupSeq;
    private bool _enabled = true;
    private bool _allTime;
    private DateTime? _fromDate;
    private string _dms02LoadProc = "";
    private string _dms02GetChangesProc = "";
    private string _sqlStagingTable = "";
    private string _sqlBronzeTable = "";
    private string _sqlBronzeMergeProc = "";
    private string _sqlSilverMergeProc = "";
    private string _sqlSilverGetChangesProc = "";
    private string _goldStagingTable = "";
    private string _goldTable = "";
    private string _goldMergeWHProc = "";

    public int PipelineTableId { get => _pipelineTableId; set => SetField(ref _pipelineTableId, value); }
    public int PipelineId { get => _pipelineId; set => SetField(ref _pipelineId, value); }
    public int TableId { get => _tableId; set => SetField(ref _tableId, value); }
    public string PipelineName { get => _pipelineName; set => SetField(ref _pipelineName, value); }
    public string BronzeTableName { get => _bronzeTableName; set => SetField(ref _bronzeTableName, value); }
    public int GroupSeq { get => _groupSeq; set => SetField(ref _groupSeq, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public bool AllTime { get => _allTime; set => SetField(ref _allTime, value); }
    public DateTime? FromDate { get => _fromDate; set => SetField(ref _fromDate, value); }

    public string Dms02LoadProc { get => _dms02LoadProc; set => SetField(ref _dms02LoadProc, value); }
    public string Dms02GetChangesProc { get => _dms02GetChangesProc; set => SetField(ref _dms02GetChangesProc, value); }
    public string SqlStagingTable { get => _sqlStagingTable; set => SetField(ref _sqlStagingTable, value); }
    public string SqlBronzeTable { get => _sqlBronzeTable; set => SetField(ref _sqlBronzeTable, value); }
    public string SqlBronzeMergeProc { get => _sqlBronzeMergeProc; set => SetField(ref _sqlBronzeMergeProc, value); }
    public string SqlSilverMergeProc { get => _sqlSilverMergeProc; set => SetField(ref _sqlSilverMergeProc, value); }

    // Gold (Fabric Warehouse) objects + the silver read the gold Copy sources.
    public string SqlSilverGetChangesProc { get => _sqlSilverGetChangesProc; set => SetField(ref _sqlSilverGetChangesProc, value); }
    public string GoldStagingTable { get => _goldStagingTable; set => SetField(ref _goldStagingTable, value); }
    public string GoldTable { get => _goldTable; set => SetField(ref _goldTable, value); }
    public string GoldMergeWHProc { get => _goldMergeWHProc; set => SetField(ref _goldMergeWHProc, value); }
}
