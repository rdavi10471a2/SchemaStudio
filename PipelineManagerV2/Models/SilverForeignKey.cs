using System.Collections.Generic;

namespace PipelineManagerV2.Models;

/// <summary>
/// A foreign key from a source table to a referenced table, used to emit a Power BI surrogate foreign key on the
/// silver table. Each column pair ties this table's local (FK) column to the referenced table's column, in key
/// order. Produced from two sources that are merged: the live declared FKs (sys.foreign_keys) and the curated
/// Schema Studio relationships store (which also carries the non-schema "tribal" FKs Excede never declares).
/// </summary>
public sealed record SilverForeignKey(
    string ReferencedTable,
    IReadOnlyList<(string Local, string Referenced)> Columns);
