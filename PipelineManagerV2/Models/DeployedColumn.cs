namespace PipelineManagerV2.Models;

/// <summary>A deployed table column as its name + a "type NULL/NOT NULL" spec, for schema comparison (generated vs live).</summary>
public sealed record DeployedColumn(string Name, string TypeSpec);
