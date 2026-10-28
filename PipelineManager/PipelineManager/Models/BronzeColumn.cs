namespace PipelineManager.Models;

/// <summary>A bronze table column as introspected: name, Fabric-warehouse-mapped SQL type, and nullability.
/// <see cref="FlagDecode"/> is overlaid from the Excede dictionary catalog at generate time (null for non-flags); when
/// present ("value=label;...") silver/gold emit a decoded sibling column next to this one.</summary>
public sealed record BronzeColumn(string Name, string SqlType, bool IsNullable)
{
    public string? FlagDecode { get; init; }
}
