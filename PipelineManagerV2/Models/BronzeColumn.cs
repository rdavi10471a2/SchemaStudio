namespace PipelineManagerV2.Models;

/// <summary>A bronze table column as introspected: name, Fabric-mapped SQL type, and nullability.
/// <see cref="FlagDecode"/>, <see cref="BusinessName"/> and <see cref="Description"/> are overlaid from the Excede
/// dictionary catalog at generate time (null when uncatalogued).</summary>
public sealed record BronzeColumn(string Name, string SqlType, bool IsNullable)
{
    /// <summary>Flag decode map ("value=label;...") -- when present, silver emits a decoded sibling column next to this one.</summary>
    public string? FlagDecode { get; init; }

    /// <summary>Business-facing name from the Excede dictionary catalog; part of the column info-property (COMMENT).</summary>
    public string? BusinessName { get; init; }

    /// <summary>Business description from the Excede dictionary catalog; emitted as the column's info-property (Delta
    /// COMMENT) on the lakehouse bronze/silver tables.</summary>
    public string? Description { get; init; }
}
