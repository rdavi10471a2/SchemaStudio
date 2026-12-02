namespace PipelineManagerV2.Models;

/// <summary>
/// The per-stage Fabric deployment targets for one stage (dev/test/prod), stored on dbo._Stage. The promoted pipeline's
/// Lookup joins _Stage on StageCode = @Stage so every table row carries that stage's targets, and the Copy/Script
/// connections resolve them via @item(). <see cref="WorkspaceName"/>/<see cref="WorkspaceId"/> are reference/clarity (the
/// pipeline uses @pipeline().DataFactory for the current workspace); <see cref="LakehouseId"/>, <see cref="WarehouseId"/>
/// and <see cref="WarehouseEndpoint"/> are what the connections actually resolve. Edited in the Settings ▸ CI-CD tab;
/// StageName/StageCode come from _Stage and are not edited here.
/// </summary>
public sealed class StageTarget
{
    public string StageCode { get; set; } = "";
    public string StageName { get; set; } = "";
    public string? WorkspaceName { get; set; }
    public string? WorkspaceId { get; set; }
    public string? LakehouseId { get; set; }
    public string? WarehouseId { get; set; }
    public string? WarehouseEndpoint { get; set; }
}
