namespace PipelineManagerV2.Models;

/// <summary>
/// The "filter by parent date" exception: a child table with no date column of its own, whose incremental window comes
/// from a PARENT table via a single-column join (child FK = parent PK -- unique, so a straight INNER JOIN can't fan out).
/// The same join is emitted at every layer against that layer's real parent table (the source Excede parent in the DMS02
/// extract, bronze.&lt;parent&gt; in the silver window), assuming the parent is already loaded for the run.
/// </summary>
public sealed record ParentDateFilter(string ParentTable, string ChildKeyColumn, string ParentKeyColumn, string ParentWindowDateColumn);
