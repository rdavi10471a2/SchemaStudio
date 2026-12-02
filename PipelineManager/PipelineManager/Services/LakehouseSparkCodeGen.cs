using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PipelineManager.Models;

namespace PipelineManager.Services;

/// <summary>
/// Generates the Fabric lakehouse Spark notebook (PySpark + Spark SQL) for one Excede source table, mirroring the
/// transforms in <see cref="BronzeCodeGen"/> (BuildFabric/BuildSilver) but targeting a schema-enabled lakehouse. Bronze
/// and silver live in the lakehouse (Spark Delta MERGE); gold lives in the Fabric WAREHOUSE and the notebook self-bootstraps
/// it -- connector land into [staging].<t> + a notebookutils.data MERGE (no proc). Each piece is exposed as its own
/// part (so the UI can show one tab per object), and <see cref="BuildNotebook"/> concatenates them into the full
/// notebook:
///   Setup                 -- params + window resolution (shared by both merges)
///   Create bronze table   -- [bronze].[t] (raw, full history)
///   Merge staging->bronze -- SourceDB + key, SourceTS-guarded (UPDATE SET * / INSERT *)
///   Create silver table   -- [silver].[t] (conformed: keys + flag decodes)
///   Merge bronze->silver  -- surrogate keys + flag decodes, windowed on the chosen date column
/// Only Spark can write a lakehouse, so the DDL lives in the notebook. The pipeline Copies the DMS02 GetChanges
/// snapshot into [staging].[t] (overwrite), then runs this notebook per table.
/// Dialect differences from the T-SQL port: identifiers are backticked; native Delta types (no varchar widths);
/// surrogate keys are concat(cast(... AS STRING)) with NULL-PROPAGATION -- any key part other than SourceDB being NULL
/// makes the whole key NULL (the deliberate fix for unset FKs, unlike T-SQL CONCAT which coalesces NULL to ''). FK
/// surrogate columns are therefore nullable; the PK surrogate is NOT NULL (the PK is never null).
/// </summary>
public static class LakehouseSparkCodeGen
{
    private const string SourceDbColumn = "SourceDB";
    private const string TableNameColumn = "TableName";
    private const string SourceTsColumn = "SourceTS";

    public const string StagingSchema = "staging";
    public const string BronzeSchema = "bronze";
    public const string SilverSchema = "silver";

    // Gold lives in the Fabric WAREHOUSE (not the lakehouse): [dbo].<t> upserted from a [staging].<t> landing. The
    // connector lands into this warehouse schema; the gold table + MERGE are warehouse T-SQL run via notebookutils.data.
    public const string GoldStagingSchema = "staging";

    public static string StagingTable(string table) => $"{StagingSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string BronzeTable(string table) => $"{BronzeSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string SilverTable(string table) => $"{SilverSchema}.{ProcNaming.SanitizeToken(table)}";
    public static string NotebookName(string table) => $"nb_{ProcNaming.SanitizeToken(table)}_Lakehouse";

    // No %%configure attach cell: the lakehouse is bound as the notebook's ATTACHED default (data item), so the
    // notebooks can pack into one shared Spark session under high-concurrency mode. Every generated notebook therefore
    // REQUIRES its default lakehouse to be attached -- the partial names (staging.<t> / bronze.<t> / silver.<t>) resolve
    // only against that attached default. Schema creation lives in Setup.

    // ---- Part: parameters cell (TOGGLE this as the notebook's "parameters cell" in Fabric) ----
    // Fabric injects the pipeline's parameter values as a NEW cell immediately AFTER the cell you toggle as the
    // parameters cell, overriding these defaults. So this cell holds ONLY the parameter variables -- the window
    // resolution that CONSUMES them lives in the Setup cell, which runs AFTER the injected overrides. (If the resolve
    // ran here it would use the defaults before the override landed.) The pipeline passes all_time + from_date from the
    // control table (_PipelineTable_Lakehouse); table_name is informational -- the DDL/merges are generated per table.
    public static string BuildParameters(string table)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"table_name = \"{ProcNaming.SanitizeToken(table)}\"");
        sb.AppendLine("all_time   = False    # pipeline overrides: True = ignore the window, load all history");
        sb.Append("from_date  = \"\"       # pipeline overrides: explicit 'YYYY-MM-DD'; blank -> use the lookback");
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
        sb.AppendLine("# This notebook (full medallion: bronze -> silver in the lakehouse, gold in the Fabric Warehouse):");
        sb.AppendLine($"#   1. create [{BronzeSchema}.{t}] / [{SilverSchema}.{t}] if absent (DDL lives here -- only Spark can write the lakehouse)");
        sb.AppendLine($"#   2. MERGE [{StagingSchema}.{t}] -> [{BronzeSchema}.{t}]   (SourceDB + key, SourceTS-guarded)");
        sb.AppendLine($"#   3. MERGE [{BronzeSchema}.{t}]  -> [{SilverSchema}.{t}]   (surrogate keys + flag decodes{(dateColumn is null ? ", full load" : $", windowed on [{dateColumn}]")})");
        sb.AppendLine($"#   4. create the gold [dbo].[{t}] in the Fabric Warehouse if absent (warehouse T-SQL via notebookutils.data)");
        sb.AppendLine($"#   5. land [{SilverSchema}.{t}] -> warehouse [staging].[{t}] (connector) then MERGE -> gold [dbo].[{t}] (SourceTS-guarded)");
        sb.AppendLine($"# NOTE: [{StagingSchema}.{t}] is created by the Copy activity (schema inferred from the DMS02 source); its column");
        sb.AppendLine($"#       types must stay compatible with [{BronzeSchema}.{t}] below for the MERGE ... UPDATE SET * / INSERT * to bind.");
        sb.AppendLine("# ============================================================================");
        return sb.ToString().TrimEnd();
    }

    // ---- Part: setup (parameters + window resolution), shared by both merges ----
    public static string BuildSetup(string table, string lookbackRange)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Ensure the medallion schemas exist (safe to re-run) ----");
        sb.AppendLine($"spark.sql(\"CREATE SCHEMA IF NOT EXISTS {StagingSchema}\")");
        sb.AppendLine($"spark.sql(\"CREATE SCHEMA IF NOT EXISTS {BronzeSchema}\")");
        sb.AppendLine($"spark.sql(\"CREATE SCHEMA IF NOT EXISTS {SilverSchema}\")");
        sb.AppendLine();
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
        sb.Append("run_metrics = {\"table\": table_name, \"all_time\": all_time, \"from_date\": from_date, \"effective_from\": effective_from}");
        return sb.ToString();
    }

    // ---- Part: create bronze table (raw copy, full history) ----
    public static string BuildCreateBronze(string table, IReadOnlyList<BronzeColumn> fullColumns)
    {
        var bronze = BronzeTable(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Create bronze (raw copy, full history) if absent ----");
        sb.AppendLine("spark.sql(\"\"\"");
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {bronze} (");
        sb.AppendLine(string.Join(Environment.NewLine, BronzeColumnLines(fullColumns)));
        sb.AppendLine(") USING DELTA");
        sb.AppendLine("\"\"\")");
        sb.Append($"print(\"[create] {bronze} ready\")");
        return sb.ToString();
    }

    // ---- Part: MERGE staging -> bronze ----
    public static string BuildMergeStagingToBronze(string table, IReadOnlyList<string> primaryKey)
    {
        var staging = StagingTable(table);
        var bronze = BronzeTable(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- MERGE staging -> bronze (identical schema -> UPDATE SET * / INSERT *) ----");
        sb.AppendLine("try:");
        sb.AppendLine("    _res = spark.sql(\"\"\"");
        sb.AppendLine($"MERGE INTO {bronze} AS tgt");
        sb.AppendLine($"USING {staging} AS src");
        sb.AppendLine("   ON  " + JoinOn(primaryKey));
        sb.AppendLine($"WHEN MATCHED AND src.`{SourceTsColumn}` > tgt.`{SourceTsColumn}` THEN UPDATE SET *");
        sb.AppendLine("WHEN NOT MATCHED THEN INSERT *");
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
        sb.AppendLine("# ---- Create silver (conformed: keys + flag decodes) if absent ----");
        sb.AppendLine("spark.sql(\"\"\"");
        sb.AppendLine($"CREATE TABLE IF NOT EXISTS {silver} (");
        sb.AppendLine(string.Join(Environment.NewLine, SilverColumnLines(fullColumns, excluded, surrogateKeys)));
        sb.AppendLine(") USING DELTA");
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
        string? dateColumn)
    {
        var bronze = BronzeTable(table);
        var silver = SilverTable(table);
        var sb = new StringBuilder();
        sb.AppendLine($"# ---- MERGE bronze -> silver (surrogate keys + decodes{(dateColumn is null ? "" : ", windowed")}) ----");
        sb.AppendLine("try:");
        sb.AppendLine("    _res = spark.sql(f\"\"\"");
        sb.AppendLine($"MERGE INTO {silver} AS tgt");
        sb.AppendLine("USING (");
        sb.AppendLine("    SELECT");
        sb.AppendLine(RenderEntries(SilverSelectEntries(fullColumns, excluded, surrogateKeys), "        "));
        sb.AppendLine($"    FROM {bronze} AS src");
        if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            // Plain concatenation (not C# interpolation) so the emitted text keeps the Python f-string placeholder.
            sb.AppendLine("    WHERE src.`" + dateColumn + "` >= '{effective_from}'");
        }
        else
        {
            sb.AppendLine("    -- no date column chosen: merging the full bronze table");
        }
        sb.AppendLine(") AS src");
        sb.AppendLine("   ON  " + JoinOn(primaryKey));
        sb.AppendLine($"WHEN MATCHED AND src.`{SourceTsColumn}` > tgt.`{SourceTsColumn}` THEN UPDATE SET *");
        sb.AppendLine("WHEN NOT MATCHED THEN INSERT *");
        sb.AppendLine("\"\"\").first()");
        sb.AppendLine("    _s = _res.asDict() if _res is not None else {}");
        sb.AppendLine("    run_metrics[\"bronze_to_silver\"] = {\"inserted\": _s.get(\"num_inserted_rows\"), \"updated\": _s.get(\"num_updated_rows\")}");
        sb.AppendLine("    print(f\"[bronze->silver] window_from={effective_from} {run_metrics['bronze_to_silver']}\")");
        sb.AppendLine("except Exception as _e:");
        sb.AppendLine("    print(f\"[bronze->silver] FAILED: {_e}\")");
        sb.Append("    raise");
        return sb.ToString();
    }

    // ---- Part: gold (Fabric Warehouse) -- explicit staging + gold DDL, truncate, connector APPEND, MERGE ----
    // A PySpark notebook can't run warehouse T-SQL via notebookutils.data (that's Python-notebook only), so the T-SQL
    // (create-if-absent, truncate, merge) runs over pyodbc authenticated with the notebook's Entra token
    // (notebookutils.credentials.getToken -- the RUN identity, no password; works unattended in a scheduled pipeline).
    // The bulk load uses the Fabric DW Spark connector in APPEND mode (keeps the explicit staging schema -- overwrite
    // would recreate it as varchar(max)). ddlBatches = explicit staging + gold DDL; mergeStatements = SourceTS-guarded
    // MERGE (or DELETE+INSERT for a keyless lookup).
    public static string BuildGoldWarehouseCell(
        string table, string goldWarehouse, string goldServer,
        IReadOnlyList<string> ddlBatches, IReadOnlyList<string> mergeStatements, string? dateColumn)
    {
        var t = ProcNaming.SanitizeToken(table);
        var silver = SilverTable(table);
        var sb = new StringBuilder();
        sb.AppendLine($"# ---- Gold (Fabric Warehouse): explicit staging + gold, truncate, connector APPEND, MERGE -> [dbo].{t}{(dateColumn is null ? "" : ", windowed")} ----");
        sb.AppendLine("# T-SQL runs over pyodbc (Entra token = the notebook's RUN identity, no password -- works unattended in a");
        sb.AppendLine("# scheduled pipeline). Bulk load uses the Fabric DW connector in APPEND mode (keeps the explicit staging");
        sb.AppendLine("# schema). PySpark can't run warehouse T-SQL via notebookutils.data (Python-notebook only), hence pyodbc.");
        sb.AppendLine("import struct");
        sb.AppendLine("import pyodbc");
        sb.AppendLine("import notebookutils");
        sb.AppendLine("import com.microsoft.spark.fabric   # registers df.write.synapsesql for the Fabric Warehouse");
        sb.AppendLine();
        sb.AppendLine($"GOLD_WAREHOUSE = \"{goldWarehouse}\"   # add this warehouse to the notebook's data items");
        sb.AppendLine($"GOLD_SERVER    = \"{goldServer}\"   # warehouse SQL endpoint (…datawarehouse.fabric.microsoft.com)");
        sb.AppendLine();
        sb.AppendLine("# Entra token for the warehouse (the run identity -- no password) -> pyodbc access-token struct");
        sb.AppendLine("_tok = notebookutils.credentials.getToken(\"https://analysis.windows.net/powerbi/api\").encode(\"UTF-16-LE\")");
        sb.AppendLine("_tok_struct = struct.pack(f\"<I{len(_tok)}s\", len(_tok), _tok)");
        sb.AppendLine("_SQL_COPT_SS_ACCESS_TOKEN = 1256");
        sb.AppendLine("_wh = pyodbc.connect(");
        sb.AppendLine("    f\"Driver={{ODBC Driver 18 for SQL Server}};Server={GOLD_SERVER};Database={GOLD_WAREHOUSE};Encrypt=yes;TrustServerCertificate=no;\",");
        sb.AppendLine("    attrs_before={_SQL_COPT_SS_ACCESS_TOKEN: _tok_struct}, autocommit=True)");
        sb.AppendLine("_cur = _wh.cursor()");
        sb.AppendLine();
        sb.AppendLine("try:");
        sb.AppendLine("    # 1) explicit staging + gold tables, create-if-absent (gold preserves history; staging is truncated each run)");
        foreach (var batch in ddlBatches)
        {
            sb.AppendLine("    _cur.execute(r\"\"\"");
            sb.AppendLine(batch.TrimEnd());
            sb.AppendLine("\"\"\")");
        }
        sb.AppendLine();
        sb.AppendLine("    # 2) truncate staging (replace this run's landing; keep the explicit schema)");
        sb.AppendLine($"    _cur.execute(\"TRUNCATE TABLE [{GoldStagingSchema}].[{t}];\")");
        sb.AppendLine();
        sb.AppendLine("    # 3) bulk-load windowed silver -> staging via the connector (APPEND keeps the explicit schema)");
        if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            sb.AppendLine($"    _gsrc = spark.sql(f\"SELECT * FROM {silver} WHERE `{dateColumn}` >= '{{effective_from}}'\")");
        }
        else
        {
            sb.AppendLine($"    _gsrc = spark.sql(\"SELECT * FROM {silver}\")   # no date column chosen: full silver");
        }
        sb.AppendLine($"    _gsrc.write.mode(\"append\").synapsesql(f\"{{GOLD_WAREHOUSE}}.{GoldStagingSchema}.{t}\")");
        sb.AppendLine();
        sb.AppendLine("    # 4) MERGE staging -> gold (SourceTS-guarded)");
        foreach (var stmt in mergeStatements)
        {
            sb.AppendLine("    _cur.execute(r\"\"\"");
            sb.AppendLine(stmt.TrimEnd());
            sb.AppendLine("\"\"\")");
        }
        sb.AppendLine($"    print(\"[silver->gold] {t}: staged + merged into [dbo].{t}\")");
        sb.AppendLine("finally:");
        sb.AppendLine("    _cur.close()");
        sb.Append("    _wh.close()");
        return sb.ToString();
    }

    // ---- Part: run receipt (MUST be the last cell -- exits with parameters + per-stage row counts) ----
    // notebookutils.notebook.exit ends the notebook and returns this JSON on the pipeline activity's output
    // (activity('Run Lakehouse Notebook').output.result.exitValue): params + rows affected at each stage, for tuning the
    // date window. Only runs on success; a failed stage raises above, which the pipeline captures as the activity error.
    public static string BuildExitReceipt(string table)
    {
        var staging = StagingTable(table);
        var bronze = BronzeTable(table);
        var silver = SilverTable(table);
        var sb = new StringBuilder();
        sb.AppendLine("# ---- Run receipt: parameters + per-stage row counts, exited for pipeline visibility ----");
        sb.AppendLine("import json");
        sb.AppendLine("import notebookutils");
        sb.AppendLine($"run_metrics[\"staging_rows\"] = spark.sql(\"SELECT COUNT(*) AS c FROM {staging}\").first()[\"c\"]");
        sb.AppendLine($"run_metrics[\"bronze_rows\"]  = spark.sql(\"SELECT COUNT(*) AS c FROM {bronze}\").first()[\"c\"]");
        sb.AppendLine($"run_metrics[\"silver_rows\"]  = spark.sql(\"SELECT COUNT(*) AS c FROM {silver}\").first()[\"c\"]");
        sb.AppendLine("print(json.dumps(run_metrics, indent=2, default=str))");
        sb.Append("notebookutils.notebook.exit(json.dumps(run_metrics, default=str))");
        return sb.ToString();
    }

    /// <summary>The full notebook: header + the five parts in order, one blank line between.</summary>
    public static string BuildNotebook(
        string table,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        string? dateColumn,
        string lookbackRange,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        IReadOnlyList<BronzeColumn> fullColumns,
        string goldWarehouse,
        string goldServer)
    {
        var stagingDdl = BronzeCodeGen.BuildGoldStagingTableCreateIfAbsent(table, fullColumns, surrogateKeys, excluded);
        var goldDdl = BronzeCodeGen.BuildGoldTableCreateIfAbsent(table, fullColumns, primaryKey, surrogateKeys, excluded);
        var goldMerge = BronzeCodeGen.BuildGoldMergeStatement(table, fullColumns, primaryKey, surrogateKeys, fullColumns, excluded);
        var goldDdlAll = stagingDdl.Concat(goldDdl).ToList();
        var parts = new[]
        {
            BuildParameters(table),
            BuildHeader(table, dateColumn),
            BuildSetup(table, lookbackRange),
            BuildCreateBronze(table, fullColumns),
            BuildMergeStagingToBronze(table, primaryKey),
            BuildCreateSilver(table, fullColumns, excluded, surrogateKeys),
            BuildMergeBronzeToSilver(table, primaryKey, fullColumns, excluded, surrogateKeys, dateColumn),
            BuildGoldWarehouseCell(table, goldWarehouse, goldServer, goldDdlAll, goldMerge, dateColumn),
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
    // Delta types (rowversion TS -> SourceTS bigint, binary kept). No decode siblings, no surrogate keys -- bronze is
    // the full raw copy. Matches BronzeCodeGen.BuildColumnDefinitions.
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
            var type = BronzeCodeGen.IsRowVersion(col.Name) ? "BIGINT" : ToSparkType(col.SqlType);
            lines.Add($"    , `{name}` {type}{(col.IsNullable ? "" : " NOT NULL")}");
        }
        return lines;
    }

    // Silver column definitions walking the FULL source order: included columns become real definitions (a flag gets a
    // decoded STRING sibling right after it); excluded ones (unchecked or binary LOB) are commented-out in place with
    // their reason; then the surrogate keys (PK surrogate NOT NULL, FK surrogates NULL -- they can null out). Matches
    // BronzeCodeGen.BuildOrderedColumnLines + the surrogate columns.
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
            var type = BronzeCodeGen.IsRowVersion(col.Name) ? "BIGINT" : ToSparkType(col.SqlType);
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
    // commented, then each surrogate key's concat() expression. Mirrors BronzeCodeGen.SilverSelectEntries.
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
                entries.Add((false, FlagCaseExpr(dest, sibling), null));
            }
        }
        foreach (var sk in surrogateKeys)
        {
            entries.Add((false, $"{SurrogateExpression(sk)} AS `{sk.OutputName}`", null));
        }
        return entries;
    }

    // Power BI surrogate key, Spark dialect: concat(cast(src.`SourceDB` AS STRING), '|', cast(src.`col` AS STRING), ...).
    // Plain concat (NOT concat_ws, NOT coalesce) so any key part other than SourceDB being NULL makes the whole key NULL.
    private static string SurrogateExpression(SilverSurrogate sk)
    {
        var parts = new List<string> { $"cast(src.`{SourceDbColumn}` AS STRING)" };
        foreach (var column in sk.Columns)
        {
            parts.Add("'|'");
            parts.Add($"cast(src.`{DestName(column)}` AS STRING)");
        }
        return $"concat({string.Join(", ", parts)})";
    }

    // Renders list entries to comma-prefixed lines: first active entry has no leading comma; later ones get ", text".
    // An excluded entry becomes a commented "--, `name` -- reason" row IN PLACE (the comma is inside the comment, so it
    // never affects the live SQL). `indent` precedes the comma/comment.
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
        notes.ContainsKey(col.Name) || (!BronzeCodeGen.IsRowVersion(col.Name) && BronzeCodeGen.IsBinaryType(col.SqlType));

    private static string Reason(string? note) =>
        string.IsNullOrWhiteSpace(note) ? "" : "  -- " + note.Replace("\r", " ").Replace("\n", " ").Trim();

    private static string DestName(string name) =>
        BronzeCodeGen.IsRowVersion(name) ? SourceTsColumn : name;

    // ---- Flag decode (Y/N + labelled) siblings -- mirrors BronzeCodeGen's flag handling ----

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

    private static string FlagCaseExpr(string sourceDest, (string OutputName, List<(string Value, string Label)> Pairs) sibling)
    {
        // Compare as strings with QUOTED literals: Excede flag codes like Y/N are string values -- unquoted (WHEN Y) Spark
        // reads them as column references it can't resolve, which drops this decode column from the source and breaks the
        // MERGE ... UPDATE SET * / INSERT * name binding. CAST the source to STRING so numeric-coded flags also match.
        var whens = string.Join(" ", sibling.Pairs.Select(p => $"WHEN '{p.Value.Replace("'", "''")}' THEN '{p.Label.Replace("'", "''")}'"));
        return $"CASE CAST(src.`{sourceDest}` AS STRING) {whens} ELSE NULL END AS `{sibling.OutputName}`";
    }

    // Maps a rendered source SQL type to the nearest Delta/Spark type. Delta is schema-on-write, so there are no
    // varchar widths; strings are STRING, the datetime family is TIMESTAMP, money/decimal are DECIMAL. Must stay
    // compatible with what the Copy infers for the staging table (see the notebook header note).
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
