using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PipelineManagerV2.Models;

namespace PipelineManagerV2.Services;

/// <summary>
/// Generates the Fabric lakehouse Spark notebook (PySpark + Spark SQL) for one Excede source table. The medallion ends
/// at silver -- there is NO warehouse/gold step in this model. Each piece is exposed as its own part (so the UI can show
/// one tab per object), and <see cref="BuildNotebook"/> concatenates them into the full notebook:
///   Setup                 -- params + window resolution (shared by both merges)
///   Create bronze table   -- [bronze].[t] (raw, full history)
///   Merge staging->bronze -- SourceDB + key, SourceTS-guarded (explicit column lists)
///   Create silver table   -- [silver].[t] (conformed: keys + flag decodes)
///   Merge bronze->silver  -- surrogate keys + flag decodes, windowed on the chosen date column
/// Only Spark can write a lakehouse, so the DDL lives in the notebook. The pipeline Copies the DMS02 GetChanges
/// snapshot into [staging].[t] (overwrite), then runs this notebook per table.
/// Dialect notes: identifiers are backticked; native Delta types (no varchar widths); surrogate keys are
/// concat(cast(... AS STRING)) with NULL-PROPAGATION -- any key part other than SourceDB being NULL makes the whole key
/// NULL (the deliberate fix for unset FKs). FK surrogate columns are therefore nullable; the PK surrogate is NOT NULL.
/// </summary>
public static class LakehouseSparkGen
{
    private const string SourceDbColumn = "SourceDB";
    private const string TableNameColumn = "TableName";
    private const string SourceTsColumn = "SourceTS";

    public const string StagingSchema = "staging";
    public const string BronzeSchema = "bronze";
    public const string SilverSchema = "silver";
    // NEW lakehouse schema for the windowed gold slice (the staging/bronze/silver schemas above are unchanged).
    public const string GoldStagingSchema = "goldstaging";

    public static string StagingTable(string table) => $"{StagingSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string BronzeTable(string table) => $"{BronzeSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string SilverTable(string table) => $"{SilverSchema}.{ProcNaming.SanitizeToken(table)}";
    // The windowed + conformed slice written each run (CTAS, overwrite) and copied to the gold warehouse. It is the ONLY
    // artifact gold reads -- already date-windowed in Spark, so the warehouse-side pipeline Copy needs no date filter.
    public static string GoldStagingTable(string table) => $"{GoldStagingSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string NotebookName(string table) => $"nb_{ProcNaming.SanitizeToken(table)}_Lakehouse";

    // No %%configure attach cell: the lakehouse is bound as the notebook's ATTACHED default (data item), so the
    // notebooks can pack into one shared Spark session under high-concurrency mode. Every generated notebook therefore
    // REQUIRES its default lakehouse to be attached -- the partial names (staging.<t> / bronze.<t> / silver.<t>) resolve
    // only against that attached default. Schema creation lives in Setup.

    // ---- Part: parameters cell (TOGGLE this as the notebook's "parameters cell" in Fabric) ----
    // Fabric injects the pipeline's parameter values as a NEW cell immediately AFTER the cell you toggle as the
    // parameters cell, overriding these defaults. So this cell holds ONLY the parameter variables -- the window
    // resolution that CONSUMES them lives in the Setup cell, which runs AFTER the injected overrides.
    public static string BuildParameters(string table)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"table_name = \"{ProcNaming.SanitizeToken(table)}\"");
        sb.AppendLine("all_time   = False    # pipeline overrides: True = ignore the window, load all history");
        sb.AppendLine("from_date  = \"\"       # pipeline overrides: explicit 'YYYY-MM-DD'; blank -> use the lookback");
        sb.Append("update_comments = \"\"  # pipeline overrides: True/False to force/suppress; blank -> follows all_time");
        return sb.ToString();
    }

    // ---- The notebook header (comment block) ----
    public static string BuildHeader(string table, string? dateColumn)
    {
        var t = ProcNaming.SanitizeToken(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ============================================================================");
        sb.AppendLine($"# Lakehouse notebook: {NotebookName(table)}   (Excede table [{table}])");
        sb.AppendLine("# Pipeline flow (per table):");
        sb.AppendLine($"#   EXEC DMS02 [{t}_Load]  ->  Copy [{t}_GetChanges] into [{StagingSchema}.{t}] (OVERWRITE)  ->  run this notebook.");
        sb.AppendLine("# This notebook (the medallion ends at silver -- no warehouse/gold step):");
        sb.AppendLine($"#   1. create [{BronzeSchema}.{t}] / [{SilverSchema}.{t}] if absent (DDL lives here -- only Spark can write the lakehouse)");
        sb.AppendLine($"#   2. MERGE [{StagingSchema}.{t}] -> [{BronzeSchema}.{t}]   (SourceDB + key, SourceTS-guarded)");
        sb.AppendLine($"#   3. MERGE [{BronzeSchema}.{t}]  -> [{SilverSchema}.{t}]   (surrogate keys + flag decodes{(dateColumn is null ? ", full load" : $", windowed on [{dateColumn}]")})");
        sb.AppendLine($"# NOTE: [{StagingSchema}.{t}] is created by the Copy activity (schema inferred from the DMS02 source); its column");
        sb.AppendLine($"#       types must stay compatible with [{BronzeSchema}.{t}] below so the MERGE's explicit column binding resolves.");
        sb.AppendLine("# ============================================================================");
        return sb.ToString().TrimEnd();
    }

    // ---- Part: setup (parameters + window resolution), shared by both merges ----
    public static string BuildSetup(string table, string lookbackRange)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# ---- Resolve the effective window (lookback = '{lookbackRange}') ----");
        sb.AppendLine("# Uses all_time / from_date from the parameters cell (the pipeline overrides them per table).");
        sb.AppendLine("# Same precedence as the DMS02 load: all_time wins, then from_date, then the selected lookback.");
        sb.AppendLine("from datetime import date, timedelta");
        sb.AppendLine();
        sb.AppendLine("# Pipeline params arrive as STRINGS -- normalize ONCE here so no downstream cell hits string-truthiness.");
        sb.AppendLine("def _as_bool(v):");
        sb.AppendLine("    return str(v).strip().lower() in (\"1\", \"true\", \"yes\", \"y\", \"t\")");
        sb.AppendLine();
        sb.AppendLine("all_time  = _as_bool(all_time)                       # a real bool everywhere downstream");
        sb.AppendLine("from_date = \"\" if from_date is None else str(from_date).strip()");
        sb.AppendLine();
        sb.AppendLine("# The 'Set descriptions' cell is expensive to re-apply every run (one ALTER per column), so gate it:");
        sb.AppendLine("# blank update_comments -> follow all_time (refresh on a full load); True/False forces/suppresses.");
        sb.AppendLine("_uc = \"\" if update_comments is None else str(update_comments).strip().lower()");
        sb.AppendLine("update_comments = all_time if _uc in (\"\", \"none\", \"null\") else _as_bool(update_comments)");
        sb.AppendLine();
        sb.AppendLine("# ---- Create the medallion schemas on a FULL load only; incrementals assume they already exist ----");
        sb.AppendLine("if all_time:");
        sb.AppendLine($"    for _schema in (\"{StagingSchema}\", \"{BronzeSchema}\", \"{SilverSchema}\", \"{GoldStagingSchema}\"):");
        sb.AppendLine("        spark.sql(f\"CREATE SCHEMA IF NOT EXISTS {_schema}\")");
        sb.AppendLine();
        sb.AppendLine("def resolve_effective_from(all_time, from_date, lookback):");
        sb.AppendLine("    if all_time:  return date(1900, 1, 1)");
        sb.AppendLine("    if from_date and from_date.lower() not in (\"none\", \"null\"):");
        sb.AppendLine("        try:");
        sb.AppendLine("            return date.fromisoformat(from_date[:10])   # tolerate a trailing time component");
        sb.AppendLine("        except ValueError:");
        sb.AppendLine("            raise ValueError(f\"from_date not ISO yyyy-MM-dd: {from_date!r}\")");
        sb.AppendLine("    today = date.today()");
        sb.AppendLine("    if lookback == \"none\":              return date(1900, 1, 1)");
        sb.AppendLine("    if lookback == \"7d\":                return today - timedelta(days=7)");
        sb.AppendLine("    if lookback == \"30d\":               return today - timedelta(days=30)");
        sb.AppendLine("    if lookback == \"60d\":               return today - timedelta(days=60)");
        sb.AppendLine("    if lookback == \"currentMonthStart\": return today.replace(day=1)");
        sb.AppendLine("    if lookback == \"priorMonthStart\":");
        sb.AppendLine("        first_of_this_month = today.replace(day=1)");
        sb.AppendLine("        return (first_of_this_month - timedelta(days=1)).replace(day=1)");
        sb.AppendLine("    return today - timedelta(days=30)");
        sb.AppendLine();
        sb.AppendLine($"effective_from = resolve_effective_from(all_time, from_date, \"{lookbackRange}\").isoformat()");
        sb.AppendLine("print(f\"Effective window from: {effective_from}\")");
        sb.AppendLine();
        sb.AppendLine("# ---- Run receipt accumulator (filled per stage, exited at the end for pipeline visibility) ----");
        sb.Append("run_metrics = {\"table\": table_name, \"all_time\": all_time, \"from_date\": from_date, \"effective_from\": effective_from, \"update_comments\": update_comments}");
        return sb.ToString();
    }

    // ---- Part: create bronze table (raw copy, full history) ----
    public static string BuildCreateBronze(string table, IReadOnlyList<BronzeColumn> fullColumns)
    {
        var bronze = BronzeTable(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Create bronze (raw copy, full history) -- CREATE IF NOT EXISTS runs every load (idempotent catalog");
        sb.AppendLine("# check, ~ms) so a first/incremental run self-heals the table instead of needing a full all_time pass first. ----");
        sb.AppendLine("spark.sql(\"\"\"");
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {bronze} (");
        sb.AppendLine(string.Join(Environment.NewLine, BronzeColumnLines(fullColumns)));
        sb.AppendLine(") USING DELTA");
        // Auto compaction: the table-level file-hygiene switch (post-write compaction) for this merge target -- it's not in
        // any resource-profile default, so the table property is how it's enabled. Optimize Write is NOT a reliable per-table
        // property in Fabric (it's driven by the workspace resource profile / Spark session), so it's set at the Environment.
        sb.AppendLine("TBLPROPERTIES (");
        sb.AppendLine("    'delta.autoOptimize.autoCompact' = 'true'");
        sb.AppendLine(")");
        sb.AppendLine("\"\"\")");
        sb.Append($"print(\"[create] {bronze} ready\")");
        return sb.ToString();
    }

    // ---- Part: MERGE staging -> bronze ----
    public static string BuildMergeStagingToBronze(string table, IReadOnlyList<string> primaryKey, IReadOnlyList<BronzeColumn> columns)
    {
        var staging = StagingTable(table);
        var bronze = BronzeTable(table);
        var keySet = KeySet(primaryKey);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- MERGE staging -> bronze (explicit column lists, SourceTS-guarded) ----");
        sb.AppendLine("try:");
        sb.AppendLine("    _res = spark.sql(\"\"\"");
        sb.AppendLine($"MERGE INTO {bronze} AS tgt");
        sb.AppendLine($"USING {staging} AS src");
        sb.AppendLine("   ON  " + JoinOn(primaryKey));
        sb.AppendLine($"WHEN MATCHED AND src.`{SourceTsColumn}` > tgt.`{SourceTsColumn}` THEN UPDATE SET");
        sb.AppendLine(RenderEntries(BronzeNameEntries(columns, c => $"tgt.`{c}` = src.`{c}`", keySet), "      "));
        sb.AppendLine("WHEN NOT MATCHED THEN INSERT (");
        sb.AppendLine(RenderEntries(BronzeNameEntries(columns, c => $"`{c}`"), "      "));
        sb.AppendLine(")");
        sb.AppendLine("VALUES (");
        sb.AppendLine(RenderEntries(BronzeNameEntries(columns, c => $"src.`{c}`"), "      "));
        sb.AppendLine(")");
        sb.AppendLine("\"\"\").first()");
        sb.AppendLine("    _m = _res.asDict() if _res is not None else {}");
        sb.AppendLine("    run_metrics[\"staging_to_bronze\"] = {\"inserted\": _m.get(\"num_inserted_rows\"), \"updated\": _m.get(\"num_updated_rows\")}");
        sb.AppendLine("    print(f\"[staging->bronze] {run_metrics['staging_to_bronze']}\")");
        sb.AppendLine("except Exception as _e:");
        sb.AppendLine("    print(f\"[staging->bronze] FAILED: {_e}\")");
        sb.Append("    raise");
        return sb.ToString();
    }

    // ---- Part: create silver table (conformed: keys + flag decodes) ----
    public static string BuildCreateSilver(
        string table,
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys)
    {
        var silver = SilverTable(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Create silver (conformed: keys + flag decodes) -- CREATE IF NOT EXISTS runs every load (idempotent");
        sb.AppendLine("# catalog check, ~ms) so a first/incremental run self-heals the table instead of needing a full all_time pass. ----");
        sb.AppendLine("spark.sql(\"\"\"");
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {silver} (");
        sb.AppendLine(string.Join(Environment.NewLine, SilverColumnLines(fullColumns, excluded, surrogateKeys)));
        sb.AppendLine(") USING DELTA");
        // Auto compaction: the table-level file-hygiene switch (post-write compaction) for this merge target -- it's not in
        // any resource-profile default, so the table property is how it's enabled. Optimize Write is NOT a reliable per-table
        // property in Fabric (it's driven by the workspace resource profile / Spark session), so it's set at the Environment.
        sb.AppendLine("TBLPROPERTIES (");
        sb.AppendLine("    'delta.autoOptimize.autoCompact' = 'true'");
        sb.AppendLine(")");
        sb.AppendLine("\"\"\")");
        sb.Append($"print(\"[create] {silver} ready\")");
        return sb.ToString();
    }

    // ---- Part: MERGE bronze -> silver (surrogate keys + decodes, windowed) ----
    public static string BuildMergeBronzeToSilver(
        string table,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        string? dateColumn,
        ParentDateFilter? parentDate = null)
    {
        var bronze = BronzeTable(table);
        var silver = SilverTable(table);
        var goldStaging = GoldStagingTable(table);
        var keySet = KeySet(primaryKey);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Build the windowed+conformed GOLD STAGING slice, then MERGE bronze -> silver from it ----");
        sb.AppendLine("try:");
        sb.AppendLine("    # 1a. Pre-create gold staging with a FIXED schema (NOT create-or-replace) so a projection change errors");
        sb.AppendLine($"    #     loud instead of silently reshaping [{goldStaging}]. The warehouse Copy into it is POSITIONAL, so a");
        sb.AppendLine("    #     reorder/add would foot gold to the wrong columns. CREATE IF NOT EXISTS runs every load (idempotent;");
        sb.AppendLine("    #     the fixed schema still can't silently reshape -- a projection change makes the INSERT OVERWRITE below throw).");
        sb.AppendLine("    spark.sql(\"\"\"");
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {goldStaging} (");
        sb.AppendLine(string.Join(Environment.NewLine, SilverColumnLines(fullColumns, excluded, surrogateKeys)));
        sb.AppendLine(") USING DELTA");
        sb.AppendLine("\"\"\")");
        sb.AppendLine();
        sb.AppendLine("    # 1b. Overwrite it with THIS run's windowed, conformed slice (surrogate keys + flag decodes"
                      + (dateColumn is null && parentDate is null ? "" : " + date window") + ").");
        sb.AppendLine("    #     INSERT OVERWRITE keeps the pinned schema; a column add/remove/reorder vs the fixed table throws here");
        sb.AppendLine("    #     instead of misaligning the positional warehouse consumer. This slice is the ONLY thing the gold Copy reads.");
        sb.AppendLine("    spark.sql(f\"\"\"");
        sb.AppendLine($"INSERT OVERWRITE {goldStaging}");
        sb.AppendLine("    SELECT");
        sb.AppendLine(RenderEntries(SilverSelectEntries(fullColumns, excluded, surrogateKeys), "        "));
        sb.AppendLine($"    FROM {bronze} AS src");
        if (parentDate is not null)
        {
            // Date-less child: window by joining the parent at THIS layer (bronze) -- child FK = parent PK (unique, so the
            // straight INNER JOIN can't fan out) -- and filtering on the parent's date. Parent assumed already loaded.
            sb.AppendLine($"    INNER JOIN {BronzeTable(parentDate.ParentTable)} AS par ON par.`{parentDate.ParentKeyColumn}` = src.`{parentDate.ChildKeyColumn}`");
            // Plain concatenation (not C# interpolation) so the emitted text keeps the Python f-string placeholder.
            sb.AppendLine("    WHERE par.`" + parentDate.ParentWindowDateColumn + "` >= '{effective_from}'");
        }
        else if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            // Plain concatenation (not C# interpolation) so the emitted text keeps the Python f-string placeholder.
            sb.AppendLine("    WHERE src.`" + dateColumn + "` >= '{effective_from}'");
        }
        else
        {
            sb.AppendLine("    -- no date column chosen: gold staging is the full conformed table");
        }
        sb.AppendLine("\"\"\")");
        sb.AppendLine();
        sb.AppendLine("    # 2. MERGE gold staging into silver (full history), explicit column lists, SourceTS-guarded.");
        sb.AppendLine("    _res = spark.sql(\"\"\"");
        sb.AppendLine($"MERGE INTO {silver} AS tgt");
        sb.AppendLine($"USING {goldStaging} AS src");
        sb.AppendLine("   ON  " + JoinOn(primaryKey));
        sb.AppendLine($"WHEN MATCHED AND src.`{SourceTsColumn}` > tgt.`{SourceTsColumn}` THEN UPDATE SET");
        sb.AppendLine(RenderEntries(SilverNameEntries(fullColumns, excluded, surrogateKeys, c => $"tgt.`{c}` = src.`{c}`", keySet), "      "));
        sb.AppendLine("WHEN NOT MATCHED THEN INSERT (");
        sb.AppendLine(RenderEntries(SilverNameEntries(fullColumns, excluded, surrogateKeys, c => $"`{c}`"), "      "));
        sb.AppendLine(")");
        sb.AppendLine("VALUES (");
        sb.AppendLine(RenderEntries(SilverNameEntries(fullColumns, excluded, surrogateKeys, c => $"src.`{c}`"), "      "));
        sb.AppendLine(")");
        sb.AppendLine("\"\"\").first()");
        sb.AppendLine("    _s = _res.asDict() if _res is not None else {}");
        sb.AppendLine("    run_metrics[\"bronze_to_silver\"] = {\"inserted\": _s.get(\"num_inserted_rows\"), \"updated\": _s.get(\"num_updated_rows\")}");
        sb.AppendLine("    print(f\"[bronze->silver] window_from={effective_from} {run_metrics['bronze_to_silver']}\")");
        sb.AppendLine("except Exception as _e:");
        sb.AppendLine("    print(f\"[bronze->silver] FAILED: {_e}\")");
        sb.Append("    raise");
        return sb.ToString();
    }

    // ---- Part: set info properties (descriptions) on the lakehouse tables/columns ----
    // Emits ALTER TABLE ... SET TBLPROPERTIES('comment'=...) for each table and ALTER TABLE ... ALTER COLUMN ... COMMENT
    // for each column, sourced from the Excede dictionary catalog (overlaid onto the columns at generate time). Each
    // column comment is a labeled block stored with real newlines (Spark SQL literals honor \n):
    //     Excede Column Name: <source>
    //     Business Name: <business name>
    //     Business Description: <business description>
    // These surface in the SQL analytics endpoint and seed the Direct Lake semantic model field descriptions. The whole
    // block is reference-only -- each comment is wrapped so a failure warns but never fails the load.
    public static string BuildComments(
        string table,
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        string? tableBusinessName,
        string? tableDescription,
        string? tableGrain)
    {
        var notes = NoteMap(excluded);
        var bronze = BronzeTable(table);
        var silver = SilverTable(table);

        // Build the body (the actual _set_comment statements); it is emitted INSIDE an `if update_comments:` guard below so
        // the ALTERs don't run on every load. update_comments is resolved in Setup (blank -> follows all_time).
        var body = new List<string>
        {
            "def _set_comment(sql):",
            "    try:",
            "        spark.sql(sql)",
            "    except Exception as _e:",
            "        print(f\"[comment] skipped: {_e}\")",
            "",
            "# --- bronze (raw, full history) ---",
            SetTableComment(bronze, TableCommentBlock(table, "Raw bronze (full history)", tableBusinessName, tableDescription, tableGrain)),
            SetColumnComment(bronze, SourceDbColumn, "Source database (conformed): which Excede instance this row came from."),
            SetColumnComment(bronze, TableNameColumn, "Source table name (conformed).")
        };
        foreach (var col in fullColumns)
        {
            if (ColumnCommentBlock(col) is { } block)
            {
                body.Add(SetColumnComment(bronze, DestName(col.Name), block));
            }
        }
        body.Add("");
        body.Add("# --- silver (conformed) ---");
        body.Add(SetTableComment(silver, TableCommentBlock(table, "Conformed silver (keys + flag decodes)", tableBusinessName, tableDescription, tableGrain)));
        body.Add(SetColumnComment(silver, SourceDbColumn, "Source database (conformed): which Excede instance this row came from."));
        body.Add(SetColumnComment(silver, TableNameColumn, "Source table name (conformed)."));
        foreach (var col in fullColumns)
        {
            if (IsExcluded(col, notes))
            {
                continue;
            }
            if (ColumnCommentBlock(col) is { } block)
            {
                body.Add(SetColumnComment(silver, DestName(col.Name), block));
            }
            if (FlagSibling(col) is { } sibling)
            {
                var label = string.IsNullOrWhiteSpace(col.BusinessName) ? DestName(col.Name) : col.BusinessName!.Trim();
                body.Add(SetColumnComment(silver, sibling.OutputName, CommentValue($"Decoded label for [{DestName(col.Name)}] ({label}).")));
            }
        }
        foreach (var sk in surrogateKeys)
        {
            var over = string.Join(" + ", new[] { SourceDbColumn }.Concat(sk.Columns));
            var role = sk.IsPrimaryKey ? "Primary surrogate key" : "Foreign surrogate key";
            body.Add(SetColumnComment(silver, sk.OutputName, CommentValue($"{role} (Power BI) over {over}.")));
        }
        body.Add("print(\"[comment] descriptions applied\")");

        var sb = new StringBuilder();
        sb.AppendLine("# ---- Set info properties (descriptions) on the lakehouse tables/columns ----");
        sb.AppendLine("# Labeled block per column (Excede column name + business name + business description) from the Excede");
        sb.AppendLine("# dictionary catalog. Surfaces in the SQL endpoint + seeds the Direct Lake model. Reference-only.");
        sb.AppendLine("# EXPENSIVE (one ALTER per column), so gated behind update_comments (resolved in Setup: blank -> follows");
        sb.AppendLine("# all_time, i.e. descriptions refresh on a full load; set True/False in the pipeline to force/suppress).");
        sb.AppendLine("if not update_comments:");
        sb.AppendLine("    print(\"[comment] skipped (update_comments is off; descriptions unchanged)\")");
        sb.Append("else:");
        foreach (var line in body)
        {
            sb.Append(Environment.NewLine);
            sb.Append(line.Length == 0 ? "" : "    " + line);
        }
        return sb.ToString();
    }

    // One _set_comment(...) call for a table-level comment (stored as the Delta 'comment' table property).
    private static string SetTableComment(string table, string block) =>
        $"_set_comment(\"ALTER TABLE {table} SET TBLPROPERTIES ('comment' = '{block}')\")";

    // One _set_comment(...) call for a column-level comment.
    private static string SetColumnComment(string table, string column, string block) =>
        $"_set_comment(\"ALTER TABLE {table} ALTER COLUMN `{column}` COMMENT '{block}'\")";

    // The labeled column block: Excede name + business name + business description, each on its own line (\n). Returns
    // null when the column carries no business metadata (nothing worth a comment beyond its own name).
    private static string? ColumnCommentBlock(BronzeColumn col)
    {
        if (string.IsNullOrWhiteSpace(col.BusinessName) && string.IsNullOrWhiteSpace(col.Description))
        {
            return null;
        }
        var lines = new List<string> { $"Excede Column Name: {CommentValue(col.Name)}" };
        if (!string.IsNullOrWhiteSpace(col.BusinessName))
        {
            lines.Add($"Business Name: {CommentValue(col.BusinessName)}");
        }
        if (!string.IsNullOrWhiteSpace(col.Description))
        {
            lines.Add($"Business Description: {CommentValue(col.Description)}");
        }
        return string.Join("\\n", lines);
    }

    // The labeled table block: Excede table + layer + business name/description/grain, skipping empties.
    private static string TableCommentBlock(string table, string layer, string? businessName, string? description, string? grain)
    {
        var lines = new List<string>
        {
            $"Excede Table: {CommentValue(table)}",
            $"Layer: {CommentValue(layer)}"
        };
        if (!string.IsNullOrWhiteSpace(businessName))
        {
            lines.Add($"Business Name: {CommentValue(businessName)}");
        }
        if (!string.IsNullOrWhiteSpace(description))
        {
            lines.Add($"Business Description: {CommentValue(description)}");
        }
        if (!string.IsNullOrWhiteSpace(grain))
        {
            lines.Add($"Grain: {CommentValue(grain)}");
        }
        return string.Join("\\n", lines);
    }

    // Sanitize a single field value for embedding inside a single-quoted Spark SQL string literal that itself lives inside
    // a double-quoted Python string: collapse whitespace/newlines to single spaces, escape backslashes (Spark honors them
    // as escapes), drop any double quote (would close the Python string), and double single quotes (close the SQL literal).
    private static string CommentValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }
        var collapsed = System.Text.RegularExpressions.Regex.Replace(value.Trim(), @"\s+", " ");
        return collapsed.Replace("\\", "\\\\").Replace("\"", "").Replace("'", "''");
    }

    // ---- Part: run receipt (MUST be the last cell -- exits with parameters + per-stage row counts) ----
    public static string BuildExitReceipt(string table)
    {
        _ = table; // kept for call-site compatibility; no per-table COUNT(*) is issued anymore
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Run receipt: parameters + merge metrics, exited for pipeline visibility ----");
        sb.AppendLine("# Per-layer row totals are recorded by the SQL log tables (in their own format), so the notebook no longer");
        sb.AppendLine("# runs COUNT(*) scans. run_metrics still carries the params + the merges' free inserted/updated counts.");
        sb.AppendLine("import json");
        sb.AppendLine("import notebookutils");
        sb.AppendLine("print(json.dumps(run_metrics, indent=2, default=str))");
        sb.Append("notebookutils.notebook.exit(json.dumps(run_metrics, default=str))");
        return sb.ToString();
    }

    /// <summary>The full notebook: header + the parts in order, one blank line between.</summary>
    public static string BuildNotebook(
        string table,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        string? dateColumn,
        string lookbackRange,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<BronzeColumn> fullColumns)
    {
        var parts = new[]
        {
            BuildParameters(table),
            BuildHeader(table, dateColumn),
            BuildSetup(table, lookbackRange),
            BuildCreateBronze(table, fullColumns),
            BuildMergeStagingToBronze(table, primaryKey, fullColumns),
            BuildCreateSilver(table, fullColumns, excluded, surrogateKeys),
            BuildMergeBronzeToSilver(table, primaryKey, fullColumns, excluded, surrogateKeys, dateColumn),
            BuildComments(table, fullColumns, excluded, surrogateKeys, null, null, null),
            BuildExitReceipt(table)
        };
        return string.Join(Environment.NewLine + Environment.NewLine, parts) + Environment.NewLine;
    }

    // Merge key = SourceDB + the source PK (dest names). Shared join predicate for both merges.
    private static string JoinOn(IReadOnlyList<string> primaryKey)
    {
        var keyColumns = new List<string> { SourceDbColumn };
        keyColumns.AddRange(primaryKey.Select(DestName));
        return string.Join(Environment.NewLine + "      AND ", keyColumns.Select(k => $"tgt.`{k}` = src.`{k}`"));
    }

    // Bronze column definitions: conformed [SourceDB]/[TableName] lead + every source column in original order, raw
    // Delta types (rowversion TS -> SourceTS bigint, binary kept). No decode siblings, no surrogate keys.
    private static List<string> BronzeColumnLines(IReadOnlyList<BronzeColumn> columns)
    {
        var lines = new List<string>
        {
            $"      `{SourceDbColumn}` STRING NOT NULL",
            $"    , `{TableNameColumn}` STRING NOT NULL"
        };
        foreach (var col in columns)
        {
            var name = DestName(col.Name);
            var type = BronzeGen.IsRowVersion(col.Name) ? "BIGINT" : ToSparkType(col.SqlType);
            lines.Add($"    , `{name}` {type}{(col.IsNullable ? "" : " NOT NULL")}");
        }
        return lines;
    }

    // Silver column definitions walking the FULL source order: included columns become real definitions (a flag gets a
    // decoded STRING sibling right after it); excluded ones (unchecked or binary LOB) are commented-out in place with
    // their reason; then the surrogate keys (PK surrogate NOT NULL, FK surrogates NULL -- they can null out).
    private static List<string> SilverColumnLines(
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys)
    {
        var notes = NoteMap(excluded);
        var lines = new List<string>
        {
            $"      `{SourceDbColumn}` STRING NOT NULL",
            $"    , `{TableNameColumn}` STRING NOT NULL"
        };
        foreach (var col in fullColumns)
        {
            if (IsExcluded(col, notes))
            {
                notes.TryGetValue(col.Name, out var note);
                lines.Add($"    --, `{col.Name}` {ToSparkType(col.SqlType)}{Reason(note)}");
                continue;
            }

            var name = DestName(col.Name);
            var type = BronzeGen.IsRowVersion(col.Name) ? "BIGINT" : ToSparkType(col.SqlType);
            lines.Add($"    , `{name}` {type}{(col.IsNullable ? "" : " NOT NULL")}");
            if (FlagSibling(col) is { } sibling)
            {
                lines.Add($"    , `{sibling.OutputName}` STRING   -- decoded from `{name}`");
            }
        }
        foreach (var sk in surrogateKeys)
        {
            // FK surrogates can be NULL when the FK is unset (NULL-propagation); only the PK surrogate is never null.
            // Spark columns are nullable BY DEFAULT and reject an explicit NULL keyword in CREATE TABLE -- so emit only
            // NOT NULL for the PK surrogate, and nothing (= nullable) for the FK surrogates.
            lines.Add($"    , `{sk.OutputName}` STRING{(sk.IsPrimaryKey ? " NOT NULL" : "")}");
        }
        return lines;
    }

    // The silver MERGE's USING SELECT list, aliased to EXACTLY the silver column names (so UPDATE SET * / INSERT *
    // bind by name): conformed lead, each source column in place (a flag also emits its decode CASE), excluded columns
    // commented, then each surrogate key's concat() expression.
    private static List<(bool Excluded, string Text, string? Note)> SilverSelectEntries(
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys)
    {
        var notes = NoteMap(excluded);
        var entries = new List<(bool, string, string?)>
        {
            (false, $"src.`{SourceDbColumn}`", null),
            (false, $"src.`{TableNameColumn}`", null)
        };
        var types = fullColumns.ToDictionary(c => c.Name, c => c.SqlType, StringComparer.OrdinalIgnoreCase);
        foreach (var col in fullColumns)
        {
            if (IsExcluded(col, notes))
            {
                notes.TryGetValue(col.Name, out var note);
                entries.Add((true, col.Name, note));
                continue;
            }

            var dest = DestName(col.Name);
            entries.Add((false, $"src.`{dest}`", null));
            if (FlagSibling(col) is { } sibling)
            {
                entries.Add((false, FlagCaseExpr(dest, col.SqlType, sibling), null));
            }
        }
        foreach (var sk in surrogateKeys)
        {
            entries.Add((false, $"{SurrogateExpression(sk, types)} AS `{sk.OutputName}`", null));
        }
        return entries;
    }

    // Merge key set = SourceDB + the source PK (dest names). Dropped from UPDATE SET (they already match on the ON clause).
    private static HashSet<string> KeySet(IReadOnlyList<string> primaryKey)
    {
        var keys = new List<string> { SourceDbColumn };
        keys.AddRange(primaryKey.Select(DestName));
        return new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
    }

    // Ordered BRONZE column-name entries (SourceDB, TableName, then every source column in order -- bronze keeps all,
    // binary included). `fmt` renders each active name; `keySkip` drops key columns from the output (UPDATE SET).
    private static List<(bool Excluded, string Text, string? Note)> BronzeNameEntries(
        IReadOnlyList<BronzeColumn> columns, Func<string, string> fmt, ISet<string>? keySkip = null)
    {
        var entries = new List<(bool, string, string?)>();
        void AddActive(string name)
        {
            if (keySkip is null || !keySkip.Contains(name))
            {
                entries.Add((false, fmt(name), null));
            }
        }

        AddActive(SourceDbColumn);
        AddActive(TableNameColumn);
        foreach (var col in columns)
        {
            AddActive(DestName(col.Name));
        }
        return entries;
    }

    // Ordered SILVER/goldstaging column-name entries, walking the FULL source order (same order as the DDL + the SELECT):
    // conformed lead, each included column (plus its flag sibling) in place, excluded columns commented out IN POSITION,
    // then the surrogate keys. `fmt` renders each active name; `keySkip` drops key columns from the output (UPDATE SET).
    private static List<(bool Excluded, string Text, string? Note)> SilverNameEntries(
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        Func<string, string> fmt,
        ISet<string>? keySkip = null)
    {
        var notes = NoteMap(excluded);
        var entries = new List<(bool, string, string?)>();
        void AddActive(string name)
        {
            if (keySkip is null || !keySkip.Contains(name))
            {
                entries.Add((false, fmt(name), null));
            }
        }

        AddActive(SourceDbColumn);
        AddActive(TableNameColumn);
        foreach (var col in fullColumns)
        {
            if (IsExcluded(col, notes))
            {
                notes.TryGetValue(col.Name, out var note);
                entries.Add((true, col.Name, note));
                continue;
            }

            AddActive(DestName(col.Name));
            if (FlagSibling(col) is { } sibling)
            {
                AddActive(sibling.OutputName);
            }
        }
        foreach (var sk in surrogateKeys)
        {
            AddActive(sk.OutputName);
        }
        return entries;
    }

    // Power BI surrogate key, Spark dialect: concat(SourceDB, '|', part, ...). A component is CAST to STRING only when it
    // isn't already a Spark string (casting a string to a string is pointless); SourceDB is varchar -> always string.
    // Null handling: a SINGLE-component key null-propagates (concat) -> NULL exactly when its one component is NULL. A
    // COMPOSITE key is NULL only when ALL components are NULL (SourceDB excluded); if some are set, it still resolves,
    // with each missing part coalesced to '' instead of null-propagating the whole key away.
    private static string SurrogateExpression(SilverSurrogate sk, IReadOnlyDictionary<string, string> columnTypes)
    {
        string Val(string column)
        {
            var dest = DestName(column);
            var needsCast = !(columnTypes.TryGetValue(column, out var t) && IsSparkString(t));
            return needsCast ? $"cast(src.`{dest}` AS STRING)" : $"src.`{dest}`";
        }

        var db = $"src.`{SourceDbColumn}`";   // varchar -> already STRING, never cast

        if (sk.Columns.Count == 1)
        {
            return $"concat({db}, '|', {Val(sk.Columns[0])})";
        }

        var allNull = string.Join(" AND ", sk.Columns.Select(c => $"src.`{DestName(c)}` IS NULL"));
        var parts = new List<string> { db };
        foreach (var column in sk.Columns)
        {
            parts.Add("'|'");
            parts.Add($"coalesce({Val(column)}, '')");
        }
        return $"CASE WHEN {allNull} THEN NULL ELSE concat({string.Join(", ", parts)}) END";
    }

    // Renders list entries to comma-prefixed lines: first active entry has no leading comma; later ones get ", text".
    // An excluded entry becomes a commented "--, `name` -- reason" row IN PLACE (the comma is inside the comment).
    private static string RenderEntries(IEnumerable<(bool Excluded, string Text, string? Note)> entries, string indent)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var (excluded, text, note) in entries)
        {
            if (sb.Length > 0)
            {
                sb.Append(Environment.NewLine);
            }
            if (excluded)
            {
                sb.Append($"{indent}--, `{text}`{Reason(note)}");
            }
            else
            {
                sb.Append(first ? $"{indent}  {text}" : $"{indent}, {text}");
                first = false;
            }
        }
        return sb.ToString();
    }

    private static Dictionary<string, string?> NoteMap(IReadOnlyList<(BronzeColumn Column, string? Note)> excluded)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (col, note) in excluded)
        {
            map[col.Name] = note;
        }
        return map;
    }

    // Binary LOBs never reach silver even if not explicitly excluded; the rowversion is exempt.
    private static bool IsExcluded(BronzeColumn col, Dictionary<string, string?> notes) =>
        notes.ContainsKey(col.Name) || (!BronzeGen.IsRowVersion(col.Name) && BronzeGen.IsBinaryType(col.SqlType));

    private static string Reason(string? note) =>
        string.IsNullOrWhiteSpace(note) ? "" : "  -- " + note.Replace("\r", " ").Replace("\n", " ").Trim();

    private static string DestName(string name) =>
        BronzeGen.IsRowVersion(name) ? SourceTsColumn : name;

    // True when a source SQL type maps to Spark STRING (char/varchar/text families, uniqueidentifier, time). Such a column
    // needs no CAST when used as a string -- casting a string to a string is pointless noise.
    private static bool IsSparkString(string? sqlType) => ToSparkType(sqlType ?? "") == "STRING";

    // ---- Flag decode (Y/N + labelled) siblings ----

    private static List<(string Value, string Label)> ParseFlagDecode(string? decode)
    {
        var pairs = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(decode))
        {
            return pairs;
        }
        foreach (var part in decode.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            var value = part[..eq].Trim();
            var label = part[(eq + 1)..].Trim();
            if (value.Length > 0 && label.Length > 0)
            {
                pairs.Add((value, label));
            }
        }
        return pairs;
    }

    private static (string OutputName, List<(string Value, string Label)> Pairs)? FlagSibling(BronzeColumn column)
    {
        var pairs = ParseFlagDecode(column.FlagDecode);
        if (pairs.Count == 0)
        {
            return null;
        }
        var suffix = pairs.Count == 2 ? "_YN" : "_Value";
        return ($"{DestName(column.Name)}{suffix}", pairs);
    }

    private static string FlagCaseExpr(string sourceDest, string sourceType, (string OutputName, List<(string Value, string Label)> Pairs) sibling)
    {
        // Compare against QUOTED literals (unquoted WHEN Y would read as an unresolvable column ref and break the
        // UPDATE SET * / INSERT * name binding). CAST the source to STRING only when it ISN'T already a string -- a
        // numeric-coded flag needs the cast to match '0'/'1'; a string flag doesn't (no point casting a string to a string).
        var expr = IsSparkString(sourceType) ? $"src.`{sourceDest}`" : $"CAST(src.`{sourceDest}` AS STRING)";
        var whens = string.Join(" ", sibling.Pairs.Select(p => $"WHEN '{p.Value.Replace("'", "''")}' THEN '{p.Label.Replace("'", "''")}'"));
        return $"CASE {expr} {whens} ELSE NULL END AS `{sibling.OutputName}`";
    }

    // Maps a rendered source SQL type to the nearest Delta/Spark type. Delta is schema-on-write, so there are no
    // varchar widths; strings are STRING, the datetime family is TIMESTAMP, money/decimal are DECIMAL.
    private static string ToSparkType(string sqlType)
    {
        var lower = (sqlType ?? "").Trim().ToLowerInvariant();
        var baseName = lower;
        string? first = null;
        int? scale = null;
        var paren = lower.IndexOf('(');
        if (paren >= 0)
        {
            baseName = lower.Substring(0, paren).Trim();
            var args = lower.Substring(paren + 1).TrimEnd(')').Split(',');
            first = args[0].Trim();
            if (args.Length > 1 && int.TryParse(args[1].Trim(), out var s))
            {
                scale = s;
            }
        }

        return baseName switch
        {
            "bit" => "BOOLEAN",
            "tinyint" => "INT",
            "smallint" => "SMALLINT",
            "int" => "INT",
            "bigint" => "BIGINT",
            "real" => "FLOAT",
            "float" => "DOUBLE",
            "money" => "DECIMAL(19,4)",
            "smallmoney" => "DECIMAL(10,4)",
            "decimal" or "numeric" => $"DECIMAL({(int.TryParse(first, out var p) ? p : 18)},{scale ?? 0})",
            "date" => "DATE",
            "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => "TIMESTAMP",
            "time" => "STRING",
            "char" or "nchar" or "varchar" or "nvarchar" or "text" or "ntext" or "sysname" or "uniqueidentifier" => "STRING",
            "binary" or "varbinary" or "image" => "BINARY",
            _ => "STRING"
        };
    }
}
