namespace PipelineManager.Models;

/// <summary>A deployed table column read from the catalog: its name and a "type NULL/NOT NULL" spec. Used to render the
/// deployed side of a table diff into the proposed script's layout, so only real schema drift shows.</summary>
public sealed record DeployedColumn(string Name, string TypeSpec);
