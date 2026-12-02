using System;

namespace PipelineManagerV2.Models;

/// <summary>
/// One (table × stage) run-config row from dbo._ExcedeETLTableStage: whether the table runs in this stage and its load
/// window (AllTime / FromDate). The three stages (dev/test/prod) let a SINGLE pipeline behave differently per workspace,
/// selected at run time by the one per-workspace @Stage variable. Loaded/edited per table in the Edit dialog; keyed by
/// the catalog TableId. StageName is display-only (from dbo._Stage); the other three are the editable knobs.
/// </summary>
public sealed class ExcedeTableStage : ObservableObject
{
    private string _stageCode = "";
    private string _stageName = "";
    private bool _enabled = true;
    private bool _allTime;
    private DateTime? _fromDate;

    public string StageCode { get => _stageCode; set => SetField(ref _stageCode, value); }
    public string StageName { get => _stageName; set => SetField(ref _stageName, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public bool AllTime { get => _allTime; set => SetField(ref _allTime, value); }
    public DateTime? FromDate { get => _fromDate; set => SetField(ref _fromDate, value); }
}
