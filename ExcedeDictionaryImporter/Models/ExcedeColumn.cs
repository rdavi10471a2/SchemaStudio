namespace ExcedeDictionaryImporter.Models;

/// <summary>One Excede column's semantic metadata (business name + description) from the vendor data
/// dictionary. Type/size/nullability are intentionally omitted -- those come from SMO, not the dictionary.</summary>
public sealed class ExcedeColumn
{
    public string TableName { get; set; } = "";
    public string ColumnName { get; set; } = "";
    public int Ordinal { get; set; }
    public string? BusinessName { get; set; }
    public string? Description { get; set; }

    /// <summary>Detected as sensitive/personal (SPI) from the dictionary -- the column's own prose or a table-level
    /// "treat as sensitive" gotcha. A hint for codegen auto-exclude from silver/gold (not a hard rule).</summary>
    public bool IsSensitive { get; set; }

    /// <summary>Detected as a boolean flag column (its description carries a "Flag: ..." enum in the dictionary).</summary>
    public bool IsFlag { get; set; }

    /// <summary>A flag with 3+ values (e.g. "Flag: -1, 0, 1" -- the tri-state Posted column), which must NOT be
    /// collapsed to Y/N. Binary flags are IsFlag &amp;&amp; !IsTernary.</summary>
    public bool IsTernary { get; set; }

    /// <summary>Machine-readable value->label decode for a flag: "value=label;..." e.g. "0=N;1=Y" (binary, auto-seeded)
    /// or "-1=Yes;0=No;1=Error" (curated). Blank labels ("-1=;0=;1=") mark a non-binary flag awaiting curation. Null
    /// for non-flags. Consumed by codegen (and reusable externally) to emit the flag's CASE decode.</summary>
    public string? FlagDecode { get; set; }
}
