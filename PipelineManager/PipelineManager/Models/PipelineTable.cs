using System;

namespace PipelineManager.Models;

/// <summary>
/// One control-table row: a Silver table's membership in a pipeline plus its run flags, and the
/// full set of objects the run touches -- the two Silver procs, the two SilverSQL (Fabric) table
/// names, and the SilverSQL merge proc. All are derived from the table name when the row is first
/// created (see MainWindow.AddTable), then stored as plain values and are freely editable, so the
/// row is the system of record for what the pipeline operates on.
/// </summary>
public sealed class PipelineTable : ObservableObject
{
    private int _pipelineTableId;
    private string _pipelineName = "";
    private string _silverTableName = "";
    private int _groupSeq;
    private bool _enabled = true;
    private bool _allTime;
    private DateTime? _fromDate;
    private string _mergeProc = "";
    private string _getProc = "";
    private string _silverSqlStagingTable = "";
    private string _silverSqlDboTable = "";
    private string _silverSqlProc = "";

    public int PipelineTableId { get => _pipelineTableId; set => SetField(ref _pipelineTableId, value); }
    public string PipelineName { get => _pipelineName; set => SetField(ref _pipelineName, value); }
    public string SilverTableName { get => _silverTableName; set => SetField(ref _silverTableName, value); }
    public int GroupSeq { get => _groupSeq; set => SetField(ref _groupSeq, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public bool AllTime { get => _allTime; set => SetField(ref _allTime, value); }
    public DateTime? FromDate { get => _fromDate; set => SetField(ref _fromDate, value); }

    public string MergeProc { get => _mergeProc; set => SetField(ref _mergeProc, value); }
    public string GetProc { get => _getProc; set => SetField(ref _getProc, value); }
    public string SilverSqlStagingTable { get => _silverSqlStagingTable; set => SetField(ref _silverSqlStagingTable, value); }
    public string SilverSqlDboTable { get => _silverSqlDboTable; set => SetField(ref _silverSqlDboTable, value); }
    public string SilverSqlProc { get => _silverSqlProc; set => SetField(ref _silverSqlProc, value); }
}
