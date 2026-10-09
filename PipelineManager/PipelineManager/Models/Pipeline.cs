namespace PipelineManager.Models;

/// <summary>
/// A Fabric pipeline -- the grouping that replaces the old "domain". Carries the workspace it lives in
/// and its pipeline name so an owning orchestrator can find it. Tables belong to a pipeline by name.
/// </summary>
public sealed class Pipeline : ObservableObject
{
    private int _pipelineId;
    private string _pipelineName = "";
    private string? _workspaceName;
    private int _runSeq;
    private bool _enabled = true;

    public int PipelineId { get => _pipelineId; set => SetField(ref _pipelineId, value); }
    public string PipelineName { get => _pipelineName; set => SetField(ref _pipelineName, value); }
    public string? WorkspaceName { get => _workspaceName; set => SetField(ref _workspaceName, value); }
    public int RunSeq { get => _runSeq; set => SetField(ref _runSeq, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
}
