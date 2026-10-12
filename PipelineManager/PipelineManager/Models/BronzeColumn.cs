namespace PipelineManager.Models;

/// <summary>A bronze table column as introspected: name, Fabric-warehouse-mapped SQL type, and nullability.</summary>
public sealed record BronzeColumn(string Name, string SqlType, bool IsNullable);
