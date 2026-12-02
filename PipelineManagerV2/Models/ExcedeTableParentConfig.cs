namespace PipelineManagerV2.Models;

/// <summary>
/// The persisted parent-date relationship for a catalog table (dbo._ExcedeETLTable): a date-less child whose
/// incremental window comes from a PARENT via a single-column join (child FK = parent PK). Loaded when a table is
/// selected, saved back on edit. UseParentDate gates whether the generator emits the parent join at all; the string
/// fields name the join + the parent's window date column (immutable catalog metadata, not per-pipeline).
/// </summary>
public sealed class ExcedeTableParentConfig
{
    public bool UseParentDate { get; set; }
    public string? ParentTable { get; set; }
    public string? ChildKeyColumn { get; set; }
    public string? ParentKeyColumn { get; set; }
    public string? ParentWindowDateColumn { get; set; }

    /// <summary>The table's OWN date column for the load window (null = no date → full table). PRIMARY windowing input;
    /// the parent-date fields are the fallback for a date-less child.</summary>
    public string? DateColumn { get; set; }

    /// <summary>The lookback token (BronzeGen.LookbackOption.Token) for the load window; null → the generator default.</summary>
    public string? Lookback { get; set; }

    /// <summary>Lakehouse clustering for bronze+silver (opt-in): "none" (default; generated output unchanged), "pk"
    /// (CLUSTER BY the merge key), or "period" (CLUSTER BY a YYYYMM period + period-aware merge).</summary>
    public string ClusterMode { get; set; } = "none";

    /// <summary>When ClusterMode = "period", the DATE column to derive the YYYYMM period from: an OWN column for a normal
    /// table, or the PARENT's column (via the join) for a date-less child. Null otherwise.</summary>
    public string? ClusterPeriodDateColumn { get; set; }

    /// <summary>Gold (Fabric Warehouse) table build mode. false (default) = CREATE-IF-ABSENT: the gold table is kept and the
    /// merge preserves accumulated history. true = DROP + CREATE each deploy: a clean rebuild for bootstrapping (gold is
    /// derived from silver, so the drop is a rebuild, not data loss — but accumulated gold-only history is discarded).</summary>
    public bool GoldDropCreate { get; set; }
}
