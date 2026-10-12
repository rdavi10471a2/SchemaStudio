using System;

namespace PipelineManager.Models;

/// <summary>
/// One control-table row: a bronze table's membership in a pipeline plus its run flags, and the objects the
/// run touches -- the on-prem bronze procs (Load / GetChanges) and the Fabric Warehouse staging/dbo table
/// names + staging merge proc. All are derived from the table name when the row is first created (see
/// MainWindow.AddTable), then stored as plain values and are freely editable, so the row is the system of
/// record for what the pipeline operates on.
/// </summary>
public sealed class PipelineTable : ObservableObject
{
    private int _pipelineTableId;
    private string _pipelineName = "";
    private string _bronzeTableName = "";
    private int _groupSeq;
    private bool _enabled = true;
    private bool _allTime;
    private DateTime? _fromDate;
    private string _loadProc = "";
    private string _getChangesProc = "";
    private string _warehouseTable = "";
    private string _warehouseMergeProc = "";

    public int PipelineTableId { get => _pipelineTableId; set => SetField(ref _pipelineTableId, value); }
    public string PipelineName { get => _pipelineName; set => SetField(ref _pipelineName, value); }
    public string BronzeTableName { get => _bronzeTableName; set => SetField(ref _bronzeTableName, value); }
    public int GroupSeq { get => _groupSeq; set => SetField(ref _groupSeq, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public bool AllTime { get => _allTime; set => SetField(ref _allTime, value); }
    public DateTime? FromDate { get => _fromDate; set => SetField(ref _fromDate, value); }

    public string LoadProc { get => _loadProc; set => SetField(ref _loadProc, value); }
    public string GetChangesProc { get => _getChangesProc; set => SetField(ref _getChangesProc, value); }
    public string WarehouseTable { get => _warehouseTable; set => SetField(ref _warehouseTable, value); }
    public string WarehouseMergeProc { get => _warehouseMergeProc; set => SetField(ref _warehouseMergeProc, value); }
}
