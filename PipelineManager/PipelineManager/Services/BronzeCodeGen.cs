using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using PipelineManager.Models;
using SchemaStudio.Data;

namespace PipelineManager.Services;

/// <summary>
/// Generates the DMS02 bronze artifacts for one Excede source table, one per review tab:
///  - Bronze table    : [db].[dbo].[t] -- conformed [SourceDB]/[TableName] lead, the source rowversion (TS)
///                      lands as [SourceTS] bigint, PK = [SourceDB] + the source key columns.
///  - Load proc       : [staging].[t_Load] -- TRUNCATE then loop the ENABLED [dbo].[_ReplicatedExcedeSources] rows,
///                      one INSERT..SELECT per source (NOLOCK, no merge), one [dbo].[_EtlMergeLog] row per run.
///  - GetChanges proc : [staging].[t_GetChanges] -- SELECT the whole bronze table for the downstream Fabric merge.
/// Mirrors the shapes the Base View Creator produced (already deployed on DMS02). Flat mirror: no FK joins, no
/// surrogate keys. The Load proc ALWAYS wires up @AllTime/@FromDate/@EffectiveFrom: when a date column is chosen it
/// filters the extract to @EffectiveFrom (initial load / down-refresh control); with no date column it emits the
/// window param plus a commented-out WHERE hook and loads the whole table, so a human can add a join to a dated
/// table and uncomment it without rebuilding the plumbing. Dates live only on this DMS02 extract. Each proc is a
/// USE batch + a CREATE OR ALTER batch; names are
/// fully qualified with the bronze database.
/// </summary>
public static class BronzeCodeGen
{
    private const string SourceDbColumn = "SourceDB";
    private const string SourceDbType = "varchar(128)";
    private const string TableNameColumn = "TableName";
    private const string TableNameType = "varchar(100)";
    private const string RowVersionColumn = "TS";
    private const string SourceTsColumn = "SourceTS";
    private const string SourceDbToken = "__SOURCE_DB__";
    private const string EtlMergeLogTable = "_EtlMergeLog";
    private const string GoldMergeLogTable = "_GoldMergeLog";
    private const string SilverMergeLogTable = "_SilverMergeLog";
    private const string ReplicatedSourcesTable = "_ReplicatedExcedeSources";

    private const string Range7 = "7d";
    private const string Range30 = "30d";
    private const string Range60 = "60d";
    private const string RangePriorMonth = "priorMonthStart";
    private const string RangeCurrentMonth = "currentMonthStart";
    private const string RangeNone = "none";   // no relative lower bound -- load all history unless @FromDate is passed

    /// <summary>A named lookback period for the Load window dropdown (Token drives the SQL threshold expression).</summary>
    public sealed record LookbackOption(string Token, string Display);

    public static IReadOnlyList<LookbackOption> LookbackOptions { get; } = new[]
    {
        new LookbackOption(RangeNone, "None (all history)"),
        new LookbackOption(Range7, "Last 7 days"),
        new LookbackOption(Range30, "Last 30 days"),
        new LookbackOption(Range60, "Last 60 days"),
        new LookbackOption(RangePriorMonth, "Prior month start"),
        new LookbackOption(RangeCurrentMonth, "Current month start")
    };

    public static string DefaultLookback => RangePriorMonth;

    /// <summary>The "no window" lookback token -- used when there is no date column (full table).</summary>
    public static string NoneLookback => RangeNone;

    public static IReadOnlyList<WarehouseArtifact> Build(
        string database,
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey,
        string? dateColumn,
        string lookbackRange)
    {
        return new List<WarehouseArtifact>
        {
            new("Bronze table (DMS02)", new[] { BuildCreateTable(database, tableName, columns, primaryKey) }),
            new("Load proc (DMS02)", BuildLoadProc(database, tableName, columns, dateColumn, lookbackRange)),
            new("GetChanges proc (DMS02)", BuildGetChangesProc(database, tableName, columns))
        };
    }

    public static string BuildCreateTable(string database, string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey)
    {
        var target = QualifiedTable(database, tableName);
        var bronzeDb = string.IsNullOrWhiteSpace(database) ? "VVG_Bronze" : database;
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- BRONZE STAGING TABLE (DMS02 / {bronzeDb}) for Excede [{tableName}].");
        sb.AppendLine($"-- Landing copy of the replicated Excede [{tableName}] rows: loaded by [staging].[{tableName}_Load]");
        sb.AppendLine($"-- (TRUNCATE + reload per source) and read by [staging].[{tableName}_GetChanges]. These rows are then");
        sb.AppendLine("-- MERGEd into the Fabric SQL DB bronze downstream -- this table is staging, not the system of record.");
        sb.AppendLine("-- [SourceDB]/[TableName] tag each row's origin; [SourceTS] (source rowversion as bigint) is the");
        sb.AppendLine("-- freshness key the downstream merge compares on.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"DROP TABLE IF EXISTS {target};");
        sb.AppendLine();
        sb.AppendLine($"CREATE TABLE {target}");
        sb.AppendLine("(");

        var lines = BuildColumnDefinitions(columns);
        AppendPrimaryKey(lines, tableName, primaryKey);

        sb.AppendLine(string.Join(Environment.NewLine, lines));
        sb.AppendLine(");");
        return sb.ToString();
    }

    // The conformed ([SourceDB]/[TableName]) + source column lines shared by the DMS02 and Fabric table builders
    // (rowversion lands as [SourceTS] bigint). Caller adds the PK (or not) and the CREATE TABLE wrapper.
    private static List<string> BuildColumnDefinitions(IReadOnlyList<BronzeColumn> columns)
    {
        var lines = new List<string>
        {
            $"      [{SourceDbColumn}] {SourceDbType} NOT NULL",
            $"    , [{TableNameColumn}] {TableNameType} NOT NULL"
        };
        foreach (var column in columns)
        {
            var name = DestColumnName(column.Name);
            var type = IsRowVersion(column.Name) ? "bigint" : column.SqlType;
            lines.Add($"    , [{name}] {type} {(column.IsNullable ? "NULL" : "NOT NULL")}");
        }
        return lines;
    }

    private static void AppendPrimaryKey(List<string> lines, string tableName, IReadOnlyList<string> primaryKey)
    {
        if (primaryKey.Count == 0)
        {
            return;
        }

        var keyColumns = new List<string> { $"[{SourceDbColumn}]" };
        keyColumns.AddRange(primaryKey.Select(k => $"[{DestColumnName(k)}]"));
        lines.Add($"    , CONSTRAINT [PK_{tableName}] PRIMARY KEY CLUSTERED ({string.Join(", ", keyColumns)})");
    }

    // ---- Fabric SQL DB (step 2): staging landing table, the real bronze table, and the merge proc. ----
    // Objects use 2-part names (the connection's catalog is the Fabric SQL DB). The pipeline Copies
    // [<t>_GetChanges] (DMS02) into [staging].[<t>], then EXECs [staging].[<t>_Merge] to upsert [bronze].[<t>].

    public static IReadOnlyList<WarehouseArtifact> BuildFabric(
        string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey)
    {
        return new List<WarehouseArtifact>
        {
            new("Staging table (SQL DB)", new[] { BuildFabricStagingTable(tableName, columns) }),
            new("Bronze table (SQL DB)", new[] { BuildFabricBronzeTable(tableName, columns, primaryKey) }),
            new("Bronze merge (SQL DB)", new[] { BuildFabricMergeProc(tableName, columns, primaryKey) })
        };
    }

    private static string BuildFabricStagingTable(string tableName, IReadOnlyList<BronzeColumn> columns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- FABRIC SQL DB STAGING TABLE [staging].[{tableName}].");
        sb.AppendLine($"-- Landing for the pipeline Copy of [{tableName}_GetChanges] (DMS02 bronze); [staging].[{tableName}_Merge]");
        sb.AppendLine($"-- then folds it into [bronze].[{tableName}]. Truncate+load each run -- no PK, not the system of record.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine("IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');");
        sb.AppendLine($"DROP TABLE IF EXISTS [staging].[{tableName}];");
        sb.AppendLine($"CREATE TABLE [staging].[{tableName}]");
        sb.AppendLine("(");
        sb.AppendLine(string.Join(Environment.NewLine, BuildColumnDefinitions(columns)));
        sb.AppendLine(");");
        return sb.ToString();
    }

    private static string BuildFabricBronzeTable(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- FABRIC SQL DB BRONZE TABLE [bronze].[{tableName}] -- the real bronze (full history, system of record).");
        sb.AppendLine($"-- [staging].[{tableName}_Merge] upserts [staging].[{tableName}] into here on [SourceDB] + the source key,");
        sb.AppendLine("-- guarded by SourceTS (no deletes). Enforced PK. WARNING: dropping it discards accumulated history --");
        sb.AppendLine("-- this is a deploy-once script, not something the pipeline runs.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine("IF SCHEMA_ID('bronze') IS NULL EXEC('CREATE SCHEMA [bronze];');");
        sb.AppendLine($"DROP TABLE IF EXISTS [bronze].[{tableName}];");
        sb.AppendLine($"CREATE TABLE [bronze].[{tableName}]");
        sb.AppendLine("(");
        var lines = BuildColumnDefinitions(columns);
        AppendPrimaryKey(lines, tableName, primaryKey);
        sb.AppendLine(string.Join(Environment.NewLine, lines));
        sb.AppendLine(");");
        return sb.ToString();
    }

    private static string BuildFabricMergeProc(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey)
    {
        var allColumns = new List<string> { SourceDbColumn, TableNameColumn };
        allColumns.AddRange(columns.Select(c => DestColumnName(c.Name)));

        var keyColumns = new List<string> { SourceDbColumn };
        keyColumns.AddRange(primaryKey.Select(DestColumnName));

        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- FABRIC SQL DB MERGE PROC [staging].[{tableName}_Merge] -- folds [staging].[{tableName}] into [bronze].[{tableName}].");
        sb.AppendLine($"-- The pipeline Copies [{tableName}_GetChanges] into staging, then EXECs this. Upsert keyed on");
        sb.AppendLine("-- [SourceDB] + the source key; WHEN MATCHED only updates when the staged row is newer");
        sb.AppendLine("-- (src.SourceTS > tgt.SourceTS). Accumulates full history -- no deletes.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"CREATE OR ALTER PROCEDURE [staging].[{tableName}_Merge]");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine();

        // No source primary key (e.g. a lookup table) -> nothing to upsert on; replace the whole table from staging.
        if (keyColumns.Count == 1)
        {
            sb.AppendLine("    -- No source primary key: replace the whole table from staging.");
            sb.AppendLine($"    DELETE FROM [bronze].[{tableName}];");
            sb.AppendLine($"    INSERT INTO [bronze].[{tableName}]");
            sb.AppendLine("    (");
            sb.AppendLine(ColumnLines(allColumns.Select(c => $"[{c}]")));
            sb.AppendLine("    )");
            sb.AppendLine("    SELECT");
            sb.AppendLine(ColumnLines(allColumns.Select(c => $"src.[{c}]")));
            sb.AppendLine($"    FROM [staging].[{tableName}] AS src;");
            sb.AppendLine("END;");
            return sb.ToString();
        }

        var updateColumns = allColumns.Where(c => !keyColumns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();

        sb.AppendLine($"    MERGE [bronze].[{tableName}] AS tgt");
        sb.AppendLine($"    USING [staging].[{tableName}] AS src");
        sb.AppendLine("       ON  " + string.Join(Environment.NewLine + "      AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]")));
        if (updateColumns.Count > 0)
        {
            sb.AppendLine("    WHEN MATCHED AND src.[SourceTS] > tgt.[SourceTS] THEN");
            sb.AppendLine("        UPDATE SET");
            sb.AppendLine("              " + string.Join(Environment.NewLine + "            , ", updateColumns.Select(c => $"tgt.[{c}] = src.[{c}]")));
        }
        sb.AppendLine("    WHEN NOT MATCHED BY TARGET THEN");
        sb.AppendLine("        INSERT");
        sb.AppendLine("        (");
        sb.AppendLine(ColumnLines(allColumns.Select(c => $"[{c}]")));
        sb.AppendLine("        )");
        sb.AppendLine("        VALUES");
        sb.AppendLine("        (");
        sb.AppendLine(ColumnLines(allColumns.Select(c => $"src.[{c}]")));
        sb.AppendLine("        );");
        sb.AppendLine("END;");
        return sb.ToString();
    }

    private static IReadOnlyList<string> BuildLoadProc(string database, string tableName, IReadOnlyList<BronzeColumn> columns, string? dateColumn, string lookbackRange)
    {
        var target = QualifiedTable(database, tableName);
        var logTable = $"[dbo].[{EtlMergeLogTable}]";
        var tableLiteral = QuoteLiteral(tableName);

        // The per-source INSERT..SELECT, emitted once as a template; the source database is the sentinel token the
        // cursor REPLACEs per ReplicatedDBName. Every ' is doubled so the template survives as an nvarchar literal.
        var template = string.Join(Environment.NewLine, BuildExtractLines(target, tableName, columns, dateColumn)).Replace("'", "''");

        var proc = new List<string>
        {
            "-- =============================================================================",
            $"-- LOAD PROC for the DMS02 bronze staging table {target}.",
            "-- Batch bronze load across every replicated Excede source: TRUNCATEs the staging table then loops the",
            "-- ENABLED [dbo].[_ReplicatedExcedeSources] rows, running one INSERT..SELECT per source (NO merge here --",
            "-- these rows are MERGEd into the Fabric SQL DB bronze downstream), retargeting the source database per",
            "-- ReplicatedDBName. @AllTime/@FromDate drive the extract window (initial load / down-refresh); dates",
            "-- live only on this DMS02 extract. One [dbo].[_EtlMergeLog] row per run; re-throws on error.",
            "-- =============================================================================",
            $"CREATE OR ALTER PROCEDURE [staging].[{tableName}_Load]",
            "    @AllTime  bit  = 0,     -- 1 = ignore the window, load all history (pipeline sets this)",
            "    @FromDate date = NULL   -- explicit start date; NULL falls back to the selected lookback",
            "AS",
            "SET NOCOUNT ON;",
            "",
            "DECLARE @StartUtc     datetime2(3) = SYSUTCDATETIME();",
            "DECLARE @RowsLoaded   bigint       = 0;"
        };

        // Always resolve the window and pass @EffectiveFrom to the dynamic SQL, even with no date column chosen:
        // the WHERE hook is pre-wired (commented out) so a human only has to add the join to a dated table and
        // uncomment it -- no @EffectiveFrom param plumbing to build by hand.
        proc.Add("-- Resolve the effective window once: @AllTime wins, then @FromDate, then the selected lookback.");
        proc.Add("DECLARE @EffectiveFrom date =");
        proc.Add("    CASE WHEN @AllTime = 1 THEN CAST('19000101' AS date)");
        proc.Add($"         ELSE ISNULL(@FromDate, {BuildDateFilterThreshold(lookbackRange)}) END;");

        proc.Add("DECLARE @ReplicatedDB sysname;");
        proc.Add("DECLARE @sql          nvarchar(max);");
        proc.Add("DECLARE @template     nvarchar(max) = N'");
        proc.Add(template);
        proc.Add("';");
        proc.Add("");
        proc.Add("BEGIN TRY");
        proc.Add($"    TRUNCATE TABLE {target};");
        proc.Add("");
        proc.Add("    DECLARE source_cursor CURSOR LOCAL FAST_FORWARD FOR");
        proc.Add("        SELECT ReplicatedDBName");
        proc.Add($"        FROM [dbo].[{ReplicatedSourcesTable}]");
        proc.Add("        WHERE IsEnabled = 1");
        proc.Add("        ORDER BY ReplicatedDBName;");
        proc.Add("");
        proc.Add("    OPEN source_cursor;");
        proc.Add("    FETCH NEXT FROM source_cursor INTO @ReplicatedDB;");
        proc.Add("");
        proc.Add("    WHILE @@FETCH_STATUS = 0");
        proc.Add("    BEGIN");
        proc.Add($"        SET @sql = REPLACE(@template, '[{SourceDbToken}]', QUOTENAME(@ReplicatedDB));");
        proc.Add($"        SET @sql = REPLACE(@sql, '''{SourceDbToken}''', '''' + @ReplicatedDB + '''');");
        proc.Add("");
        proc.Add("        EXEC sys.sp_executesql @sql, N'@EffectiveFrom date', @EffectiveFrom;");
        proc.Add("        SET @RowsLoaded += @@ROWCOUNT;");
        proc.Add("");
        proc.Add("        FETCH NEXT FROM source_cursor INTO @ReplicatedDB;");
        proc.Add("    END");
        proc.Add("");
        proc.Add("    CLOSE source_cursor;");
        proc.Add("    DEALLOCATE source_cursor;");
        proc.Add("");
        proc.AddRange(MergeLogInsertLines(logTable, tableLiteral, succeeded: true));
        proc.Add("END TRY");
        proc.Add("BEGIN CATCH");
        proc.Add("    IF CURSOR_STATUS('local', 'source_cursor') >= 0");
        proc.Add("    BEGIN");
        proc.Add("        CLOSE source_cursor;");
        proc.Add("        DEALLOCATE source_cursor;");
        proc.Add("    END");
        proc.Add("");
        proc.AddRange(MergeLogInsertLines(logTable, tableLiteral, succeeded: false));
        proc.Add("");
        proc.Add("    THROW;  -- re-raise so the Fabric pipeline sees the failure");
        proc.Add("END CATCH;");

        return BatchesWithUse(database, proc);
    }

    // One source's INSERT..SELECT: SourceDB + TableName lead, then every column (rowversion -> bigint as SourceTS),
    // FROM the source table qualified with the per-row sentinel token. When a date column is chosen it filters to
    // @EffectiveFrom on that column; with no date column it loads the whole table and emits a commented-out WHERE
    // hook (the human adds a join to a dated table and uncomments it).
    private static List<string> BuildExtractLines(string destinationTable, string tableName, IReadOnlyList<BronzeColumn> columns, string? dateColumn)
    {
        var alias = QuoteId(tableName);
        var insertCols = new List<string> { $"[{SourceDbColumn}]", $"[{TableNameColumn}]" };
        insertCols.AddRange(columns.Select(c => $"[{DestColumnName(c.Name)}]"));

        var selectVals = new List<string>
        {
            $"'{SourceDbToken}' AS [{SourceDbColumn}]",
            $"{QuoteLiteral(tableName)} AS [{TableNameColumn}]"
        };
        selectVals.AddRange(columns.Select(c =>
            IsRowVersion(c.Name)
                ? $"CONVERT(bigint, {alias}.[{RowVersionColumn}]) AS [{SourceTsColumn}]"
                : $"{alias}.[{c.Name}]"));

        var lines = new List<string>
        {
            $"INSERT INTO {destinationTable}",
            "(",
            "      " + string.Join(Environment.NewLine + "    , ", insertCols),
            ")",
            "SELECT",
            "      " + string.Join(Environment.NewLine + "    , ", selectVals)
        };

        var fromLine = $"FROM [{SourceDbToken}].[dbo].[{tableName}] AS {alias} WITH (NOLOCK)";
        lines.Add(fromLine);
        if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            lines.Add($"WHERE {alias}.[{dateColumn}] >= @EffectiveFrom");
        }
        else
        {
            // No date column was chosen, so this loads the full table. The window param (@EffectiveFrom) is still
            // wired up above: to filter, JOIN {alias} to a table that carries a date and uncomment the WHERE,
            // pointing it at that column -- e.g. INNER JOIN [__SOURCE_DB__].[dbo].[Other] AS o ON o.[Key] = {alias}.[Key]
            lines.Add($"-- WHERE o.[<DateColumn>] >= @EffectiveFrom");
        }

        lines.Add(";");

        return lines;
    }

    private static IReadOnlyList<string> BuildGetChangesProc(string database, string tableName, IReadOnlyList<BronzeColumn> columns)
    {
        var bronzeTable = QualifiedTable(database, tableName);
        var cols = new List<string> { SourceDbColumn, TableNameColumn };
        cols.AddRange(columns.Select(c => DestColumnName(c.Name)));

        var proc = new List<string>
        {
            "-- =============================================================================",
            $"-- GETCHANGES PROC for the DMS02 bronze staging table {bronzeTable}.",
            "-- Returns the whole staging table as the change-set for the downstream MERGE into the Fabric SQL DB",
            $"-- bronze. No params/filter: [{tableName}_Load] already truncated + reloaded staging, so the table IS the window.",
            "-- =============================================================================",
            $"CREATE OR ALTER PROCEDURE [staging].[{tableName}_GetChanges]",
            "AS",
            "BEGIN",
            "    SET NOCOUNT ON;",
            "",
            "    SELECT"
        };
        for (var i = 0; i < cols.Count; i++)
        {
            proc.Add(i == 0 ? $"          [{cols[i]}]" : $"        , [{cols[i]}]");
        }
        proc.Add($"    FROM {bronzeTable};");
        proc.Add("END;");

        return BatchesWithUse(database, proc);
    }

    // Relative lower-bound expression for the chosen lookback, evaluated by SQL Server at run time.
    private static string BuildDateFilterThreshold(string range) => range switch
    {
        RangeNone => "CAST('19000101' AS date)",   // no window -- all history unless @FromDate is passed
        Range7 => "DATEADD(DAY, -7, CAST(GETDATE() AS date))",
        Range60 => "DATEADD(DAY, -60, CAST(GETDATE() AS date))",
        RangePriorMonth => "DATEADD(MONTH, DATEDIFF(MONTH, 0, GETDATE()) - 1, 0)",
        RangeCurrentMonth => "DATEADD(MONTH, DATEDIFF(MONTH, 0, GETDATE()), 0)",
        _ => "DATEADD(DAY, -30, CAST(GETDATE() AS date))" // Range30 (default)
    };

    // ---- Silver (Fabric SQL DB, step 3): silver.<t> + silver.<t>_MergeSilver. ----
    // Silver lives in the SAME Fabric SQL DB as bronze, so the merge is LOCAL: it reads [bronze].[<t>] (bronze, full
    // history), computes the Power BI surrogate keys, and upserts into [silver].[<t>] on [SourceDB] + the source key,
    // guarded by SourceTS. No cross-engine read, no warehouse, no staging copy -- the move to the warehouse (gold) is a
    // separate second hop. Azure SQL dialect: native types, enforced PK. Surrogate keys (one PK surrogate + one per
    // foreign key) come from SilverKeyPlanner (live FKs merged with the Schema Studio relationships), named like BVC.

    public static IReadOnlyList<WarehouseArtifact> BuildSilver(
        string tableName, IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys,
        string? dateColumn, string lookbackRange,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        return new List<WarehouseArtifact>
        {
            new("Silver table (SQL DB)", new[] { BuildSilverTable(tableName, columns, primaryKey, surrogateKeys, excluded, allColumns) }),
            new("Silver GetChanges for gold (SQL DB)", BuildSilverGetChanges(tableName, columns, surrogateKeys, dateColumn, lookbackRange, allColumns ?? columns, excluded)),
            new("Silver merge (SQL DB)", BuildSilverMergeProc(tableName, columns, primaryKey, surrogateKeys, dateColumn, lookbackRange, allColumns ?? columns, excluded))
        };
    }

    private static string BuildSilverTable(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null, IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        var target = $"[silver].[{tableName}]";

        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- SILVER TABLE (Fabric SQL DB) [silver].[{tableName}] -- conformed from bronze [bronze].[{tableName}].");
        sb.AppendLine($"-- Upserted LOCALLY by [silver].[{tableName}_MergeSilver] (same DB, no cross-engine, SourceTS-guarded).");
        sb.AppendLine("-- Azure SQL dialect: native types, enforced PK on [SourceDB] + the source key. Carries the Power BI");
        sb.AppendLine("-- surrogate key(s). WARNING: dropping it discards silver history -- deploy-once.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine("IF SCHEMA_ID('silver') IS NULL EXEC('CREATE SCHEMA [silver];');");
        sb.AppendLine($"DROP TABLE IF EXISTS {target};");
        sb.AppendLine();
        sb.AppendLine($"CREATE TABLE {target}");
        sb.AppendLine("(");

        // Conformed [SourceDB]/[TableName] + source columns in ORIGINAL order (native types; TS -> SourceTS bigint).
        // Excluded columns (user-unchecked, binary LOBs) appear commented-out in place with their reason.
        var lines = BuildOrderedColumnLines(allColumns ?? columns, excluded, c => c.SqlType);

        // Power BI surrogate key columns: one PK surrogate + one per foreign key (SourceDB + the composing columns).
        foreach (var sk in surrogateKeys)
        {
            lines.Add($"    , [{sk.OutputName}] {SurrogateSkType(allColumns ?? columns, sk.Columns)} NOT NULL");
        }

        // Enforced PK on [SourceDB] + the source key. Distinct name from the bronze PK (same DB, different schema).
        if (primaryKey.Count > 0)
        {
            var keyColumns = new List<string> { $"[{SourceDbColumn}]" };
            keyColumns.AddRange(primaryKey.Select(k => $"[{DestColumnName(k)}]"));
            lines.Add($"    , CONSTRAINT [PK_silver_{tableName}] PRIMARY KEY CLUSTERED ({string.Join(", ", keyColumns)})");
        }

        sb.AppendLine(string.Join(Environment.NewLine, lines));
        sb.AppendLine(");");
        return sb.ToString();
    }

    private static IReadOnlyList<string> BuildSilverMergeProc(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys, string? dateColumn, string lookbackRange, IReadOnlyList<BronzeColumn> fullColumns, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null)
    {
        var silver = $"[silver].[{tableName}]";
        var bronze = $"[bronze].[{tableName}]";   // LOCAL -- bronze and silver share the Fabric SQL DB (full-history bronze)
        var logTable = $"[silver].[{SilverMergeLogTable}]";
        var tableLiteral = QuoteLiteral(tableName);

        // Omit binary LOBs/secrets from silver (kept in bronze only) -- matches BuildSilverTable's column set.
        var silverColumns = columns.Where(c => IsRowVersion(c.Name) || !IsBinaryType(c.SqlType)).ToList();

        var allColumns = new List<string> { SourceDbColumn, TableNameColumn };
        allColumns.AddRange(DataColumnNames(silverColumns));
        allColumns.AddRange(surrogateKeys.Select(sk => sk.OutputName));

        var keyColumns = new List<string> { SourceDbColumn };
        keyColumns.AddRange(primaryKey.Select(DestColumnName));
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        var updateColumns = allColumns.Where(c => !keySet.Contains(c)).ToList();

        var windowFilter = string.IsNullOrWhiteSpace(dateColumn) ? null : $"src.[{dateColumn}] >= @EffectiveFrom";

        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- SILVER MERGE [staging].[{tableName}_MergeSilver] (Fabric SQL DB) -- folds bronze [bronze].[{tableName}] into [silver].[{tableName}].");
        sb.AppendLine("-- LOCAL to the Fabric SQL DB (same engine as bronze -- no cross-engine read, no lag). Computes the Power BI");
        sb.AppendLine("-- surrogate keys, upserts on [SourceDB] + the source key, guarded by SourceTS (newer wins). Windowed on the");
        sb.AppendLine("-- chosen date column via @AllTime/@FromDate -- the SAME window as the DMS02 load. TRY/CATCH: writes one");
        sb.AppendLine("-- [silver].[_SilverMergeLog] row per run (inserted/updated/deleted + timing); on error logs the message + re-throws.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"CREATE OR ALTER PROCEDURE [staging].[{tableName}_MergeSilver]");
        sb.AppendLine("    @AllTime  bit  = 0,     -- 1 = ignore the window, merge all bronze history (pipeline sets this)");
        sb.AppendLine("    @FromDate date = NULL   -- explicit start date; NULL falls back to the selected lookback");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine();
        sb.AppendLine("    -- Same window as the DMS02 load: @AllTime wins, then @FromDate, then the selected lookback.");
        sb.AppendLine("    DECLARE @EffectiveFrom date =");
        sb.AppendLine("        CASE WHEN @AllTime = 1 THEN CAST('19000101' AS date)");
        sb.AppendLine($"             ELSE ISNULL(@FromDate, {BuildDateFilterThreshold(lookbackRange)}) END;");
        sb.AppendLine();
        sb.AppendLine("    DECLARE @StartUtc datetime2(3) = SYSUTCDATETIME();");
        sb.AppendLine("    DECLARE @EndUtc datetime2(3);");
        sb.AppendLine("    DECLARE @Staged bigint = 0, @Inserted bigint = 0, @Updated bigint = 0, @Deleted bigint = 0;");
        sb.AppendLine();
        sb.AppendLine("    BEGIN TRY");
        if (windowFilter is not null)
        {
            sb.AppendLine($"        SELECT @Staged = COUNT(*) FROM {bronze} AS src WHERE {windowFilter};");
        }
        else
        {
            sb.AppendLine($"        SELECT @Staged = COUNT(*) FROM {bronze} AS src;   -- no date column: full bronze");
        }
        sb.AppendLine();

        // No source primary key (lookup): nothing to upsert on -> replace the whole silver table from bronze.
        if (keyColumns.Count == 1)
        {
            sb.AppendLine("        -- No source primary key (lookup): replace the whole silver table from bronze.");
            sb.AppendLine($"        DELETE FROM {silver};");
            sb.AppendLine("        SET @Deleted = @@ROWCOUNT;");
            sb.AppendLine();
            sb.AppendLine($"        INSERT INTO {silver}");
            sb.AppendLine("        (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "        "));
            sb.AppendLine("        )");
            sb.AppendLine("        SELECT");
            sb.AppendLine(RenderColEntries(SilverSelectEntries(fullColumns, excluded, surrogateKeys, columns), "            "));
            if (windowFilter is not null)
            {
                sb.AppendLine($"        FROM {bronze} AS src");
                sb.AppendLine($"        WHERE {windowFilter};");
            }
            else
            {
                sb.AppendLine($"        FROM {bronze} AS src;   -- no date column chosen; replacing from full bronze");
            }
            sb.AppendLine("        SET @Inserted = @@ROWCOUNT;");
        }
        else
        {
            sb.AppendLine("        -- Standard MERGE pattern: OUTPUT $action into a table variable, then count the actions.");
            sb.AppendLine("        DECLARE @changes TABLE ([Action] varchar(10));");
            sb.AppendLine();
            sb.AppendLine($"        MERGE {silver} AS tgt");
            sb.AppendLine("        USING (");
            sb.AppendLine("            SELECT");
            sb.AppendLine(RenderColEntries(SilverSelectEntries(fullColumns, excluded, surrogateKeys, columns), "                "));
            sb.AppendLine($"            FROM {bronze} AS src");
            if (windowFilter is not null)
            {
                sb.AppendLine($"            WHERE {windowFilter}");
            }
            else
            {
                sb.AppendLine("            -- WHERE src.[<DateColumn>] >= @EffectiveFrom   -- no date column: merging full bronze");
            }
            sb.AppendLine("        ) AS src");
            sb.AppendLine("           ON  " + string.Join(Environment.NewLine + "          AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]")));
            if (updateColumns.Count > 0)
            {
                sb.AppendLine("        WHEN MATCHED AND src.[SourceTS] > tgt.[SourceTS] THEN");
                sb.AppendLine("            UPDATE SET");
                sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"tgt.[{c}] = src.[{c}]", keySet), "                "));
            }
            sb.AppendLine("        WHEN NOT MATCHED BY TARGET THEN");
            sb.AppendLine("            INSERT");
            sb.AppendLine("            (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "        "));
            sb.AppendLine("            )");
            sb.AppendLine("            VALUES");
            sb.AppendLine("            (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"src.[{c}]"), "        "));
            sb.AppendLine("            )");
            sb.AppendLine("        OUTPUT $action INTO @changes;");
            sb.AppendLine();
            sb.AppendLine("        SELECT @Inserted = SUM(CASE WHEN [Action] = 'INSERT' THEN 1 ELSE 0 END),");
            sb.AppendLine("               @Updated  = SUM(CASE WHEN [Action] = 'UPDATE' THEN 1 ELSE 0 END),");
            sb.AppendLine("               @Deleted  = SUM(CASE WHEN [Action] = 'DELETE' THEN 1 ELSE 0 END)");
            sb.AppendLine("        FROM @changes;");
        }

        sb.AppendLine();
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: true)));
        sb.AppendLine("    END TRY");
        sb.AppendLine("    BEGIN CATCH");
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: false)));
        sb.AppendLine();
        sb.AppendLine("        THROW;  -- re-raise so the Fabric pipeline sees the failure");
        sb.AppendLine("    END CATCH;");
        sb.AppendLine("END;");
        return SilverProcBatches(sb.ToString());
    }

    // The windowed change-set the gold Copy reads from silver. Lives in the Fabric SQL DB (silver's engine), so the
    // pipeline Copy reads it LIVE and lands it in the gold warehouse staging. Reads the surrogate keys DIRECTLY from
    // silver (already computed there -- no recompute). Same @AllTime/@FromDate window as the DMS02 load / silver merge.
    private static IReadOnlyList<string> BuildSilverGetChanges(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<SilverSurrogate> surrogateKeys, string? dateColumn, string lookbackRange, IReadOnlyList<BronzeColumn> fullColumns, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null)
    {
        var silver = $"[silver].[{tableName}]";
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- SILVER GETCHANGES [staging].[{tableName}_GetChangesSilver] (Fabric SQL DB) -- windowed change-set of");
        sb.AppendLine($"-- [silver].[{tableName}] for the gold Copy. Reads the Power BI surrogate keys DIRECTLY from silver");
        sb.AppendLine("-- (already computed there -- no recompute). Same @AllTime/@FromDate window as the DMS02 load / silver merge.");
        sb.AppendLine("-- The pipeline Copies this (live) into the gold warehouse [staging].[<t>]; no binary (silver drops it).");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"CREATE OR ALTER PROCEDURE [staging].[{tableName}_GetChangesSilver]");
        sb.AppendLine("    @AllTime  bit  = 0,     -- 1 = ignore the window, return all silver history (pipeline sets this)");
        sb.AppendLine("    @FromDate date = NULL   -- explicit start date; NULL falls back to the selected lookback");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine();
        sb.AppendLine("    -- Same window as the DMS02 load: @AllTime wins, then @FromDate, then the selected lookback.");
        sb.AppendLine("    DECLARE @EffectiveFrom date =");
        sb.AppendLine("        CASE WHEN @AllTime = 1 THEN CAST('19000101' AS date)");
        sb.AppendLine($"             ELSE ISNULL(@FromDate, {BuildDateFilterThreshold(lookbackRange)}) END;");
        sb.AppendLine();
        sb.AppendLine("    SELECT");
        sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "        "));
        if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            sb.AppendLine($"    FROM {silver}");
            sb.AppendLine($"    WHERE [{dateColumn}] >= @EffectiveFrom;");
        }
        else
        {
            sb.AppendLine($"    FROM {silver};   -- no date column chosen; returns full silver");
        }
        sb.AppendLine("END;");
        return SilverProcBatches(sb.ToString());
    }

    // CREATE OR ALTER PROCEDURE must be first in its own batch, so the staging-schema guard ships as a prior batch.
    // (The silver schema + table are created by the Silver table script; this proc only needs the staging schema.)
    private static IReadOnlyList<string> SilverProcBatches(string procText) => new[]
    {
        "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');",
        procText
    };

    // ---- Gold (Fabric Warehouse, step 4): warehouse staging table + gold table + staging.<t>_MergeWH. ----
    // Gold lives in the Fabric WAREHOUSE (a different engine than silver), so the pipeline Copies [silver].<t> (Fabric
    // SQL DB, LIVE read) into the warehouse [staging].<t> (committed) and <t>_MergeWH folds staging -> [dbo].<t> LOCALLY
    // -- no cross-DB read, no mirror lag; the committed Copy is the deterministic bridge. Shape mirrors SILVER (same
    // conformed + data + surrogate-key columns). Warehouse dialect: byte-varchar types (already mapped), and the PK is a
    // separate NONCLUSTERED NOT ENFORCED constraint added via ALTER (Fabric Warehouse rejects an inline/CLUSTERED PK).
    public static IReadOnlyList<WarehouseArtifact> BuildGold(
        string tableName, IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        return new List<WarehouseArtifact>
        {
            new("Gold staging table (Warehouse)", BuildGoldStagingTable(tableName, columns, surrogateKeys, excluded, allColumns)),
            new("Gold table (Warehouse)", BuildGoldTable(tableName, columns, primaryKey, surrogateKeys, excluded, allColumns)),
            new("Gold merge (Warehouse)", BuildGoldMergeProc(tableName, columns, primaryKey, surrogateKeys, allColumns ?? columns, excluded))
        };
    }

    private static IReadOnlyList<string> BuildGoldStagingTable(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<SilverSurrogate> surrogateKeys, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null, IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- GOLD STAGING TABLE (Fabric Warehouse) [staging].[{tableName}] -- Copy landing for silver rows.");
        sb.AppendLine($"-- The pipeline Copies [silver].[{tableName}] (Fabric SQL DB, live) into here; [staging].[{tableName}_MergeWH]");
        sb.AppendLine($"-- then folds it into [dbo].[{tableName}]. Truncate+load each run -- no PK, not the system of record.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"DROP TABLE IF EXISTS [staging].[{tableName}];");
        sb.AppendLine($"CREATE TABLE [staging].[{tableName}]");
        sb.AppendLine("(");
        // Same column layout as the gold table (warehouse types): source columns in original order, excluded/binary ones
        // commented-out in place with their note, then the surrogate keys -- so the excluded columns are visible here too.
        var lines = BuildOrderedColumnLines(allColumns ?? columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            lines.Add($"    , [{sk.OutputName}] {SurrogateSkType(allColumns ?? columns, sk.Columns)} NOT NULL");
        }
        sb.AppendLine(string.Join(Environment.NewLine, lines));
        sb.AppendLine(");");
        return new[]
        {
            "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');",
            sb.ToString()
        };
    }

    private static IReadOnlyList<string> BuildGoldTable(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null, IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        var create = new StringBuilder();
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"-- GOLD TABLE (Fabric Warehouse) [dbo].[{tableName}] -- the gold layer.");
        create.AppendLine($"-- Upserted LOCALLY by [staging].[{tableName}_MergeWH] from [staging].[{tableName}] (SourceTS-guarded, no deletes).");
        create.AppendLine("-- Dropped + recreated each apply so it always matches the generated shape (same as silver). Warehouse");
        create.AppendLine("-- dialect: byte-varchar types; the PK is added separately (next batch) as NONCLUSTERED NOT ENFORCED.");
        create.AppendLine("-- WARNING: dropping discards gold history -- acceptable while gold isn't yet the system of record.");
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"DROP TABLE IF EXISTS [dbo].[{tableName}];");
        create.AppendLine($"CREATE TABLE [dbo].[{tableName}]");
        create.AppendLine("(");
        // Source columns in ORIGINAL order (warehouse-mapped types), excluded ones commented-out in place, then the SKs.
        var goldLines = BuildOrderedColumnLines(allColumns ?? columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            goldLines.Add($"    , [{sk.OutputName}] {SurrogateSkType(allColumns ?? columns, sk.Columns)} NOT NULL");
        }
        create.AppendLine(string.Join(Environment.NewLine, goldLines));
        create.AppendLine(");");

        var batches = new List<string> { create.ToString() };

        if (primaryKey.Count > 0)
        {
            var keyColumns = new List<string> { $"[{SourceDbColumn}]" };
            keyColumns.AddRange(primaryKey.Select(k => $"[{DestColumnName(k)}]"));
            var pk = new StringBuilder();
            pk.AppendLine("-- Fabric Warehouse PK: NONCLUSTERED NOT ENFORCED, added only if the table has no PK yet.");
            pk.AppendLine($"IF OBJECT_ID('[dbo].[{tableName}]') IS NOT NULL");
            pk.AppendLine($"   AND NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE [type] = 'PK' AND parent_object_id = OBJECT_ID('[dbo].[{tableName}]'))");
            pk.AppendLine($"    ALTER TABLE [dbo].[{tableName}] ADD CONSTRAINT [PK_gold_{tableName}] PRIMARY KEY NONCLUSTERED ({string.Join(", ", keyColumns)}) NOT ENFORCED;");
            batches.Add(pk.ToString());
        }

        return batches;
    }

    // ---- Gold table for the LAKEHOUSE medallion: [dbo].[<t>] in the Fabric Warehouse, CREATE-IF-ABSENT. ----
    // Unlike BuildGold's drop+recreate, this PRESERVES the upserted gold history (gold is the serving system of record;
    // the silver->gold MERGE runs in the notebook -- connector land into [staging].[<t>] + a notebookutils.data MERGE --
    // so no staging table or merge proc is generated here). Full explicit warehouse-typed columns: a serving copy of
    // silver (conformed [SourceDB]/[TableName] lead + source columns in order + flag decodes + surrogate keys). The PK is
    // a separate NONCLUSTERED NOT ENFORCED constraint, added only if the table has none yet. Apply to GoldWarehouseConnection.
    public static IReadOnlyList<string> BuildGoldTableCreateIfAbsent(
        string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        var create = new StringBuilder();
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"-- GOLD TABLE (Fabric Warehouse) [dbo].[{tableName}] -- the gold serving layer (copy of silver).");
        create.AppendLine("-- CREATED ONLY IF ABSENT so the upserted gold history is preserved; the notebook merges");
        create.AppendLine($"-- [staging].[{tableName}] -> [dbo].[{tableName}] (SourceTS-guarded). Warehouse dialect: byte-varchar");
        create.AppendLine("-- types; the PK is added separately as NONCLUSTERED NOT ENFORCED (only if the table has none yet).");
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"IF OBJECT_ID('[dbo].[{tableName}]') IS NULL");
        create.AppendLine($"CREATE TABLE [dbo].[{tableName}]");
        create.AppendLine("(");
        var goldLines = BuildOrderedColumnLines(allColumns ?? columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            // Match silver: PK surrogate NOT NULL, FK surrogates NULL (they null-propagate when the FK is unset).
            goldLines.Add($"    , [{sk.OutputName}] {SurrogateSkType(allColumns ?? columns, sk.Columns)} {(sk.IsPrimaryKey ? "NOT NULL" : "NULL")}");
        }
        create.AppendLine(string.Join(Environment.NewLine, goldLines));
        create.AppendLine(");");

        var batches = new List<string> { create.ToString() };

        if (primaryKey.Count > 0)
        {
            var keyColumns = new List<string> { $"[{SourceDbColumn}]" };
            keyColumns.AddRange(primaryKey.Select(k => $"[{DestColumnName(k)}]"));
            var pk = new StringBuilder();
            pk.AppendLine("-- Fabric Warehouse PK: NONCLUSTERED NOT ENFORCED, added only if the table has no PK yet.");
            pk.AppendLine($"IF OBJECT_ID('[dbo].[{tableName}]') IS NOT NULL");
            pk.AppendLine($"   AND NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE [type] = 'PK' AND parent_object_id = OBJECT_ID('[dbo].[{tableName}]'))");
            pk.AppendLine($"    ALTER TABLE [dbo].[{tableName}] ADD CONSTRAINT [PK_gold_{tableName}] PRIMARY KEY NONCLUSTERED ({string.Join(", ", keyColumns)}) NOT ENFORCED;");
            batches.Add(pk.ToString());
        }

        return batches;
    }

    // Explicit STAGING table for the lakehouse gold hop: [staging].[<t>] in the Fabric Warehouse, create-if-absent, NO PK.
    // Same explicit warehouse-typed columns as gold (a landing mirror of silver); TRUNCATED + connector-APPENDED each run,
    // then merged into [dbo].[<t>]. Created EXPLICITLY (not connector-inferred varchar(max)). First batch ensures the schema.
    public static IReadOnlyList<string> BuildGoldStagingTableCreateIfAbsent(
        string tableName, IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        IReadOnlyList<BronzeColumn>? allColumns = null)
    {
        var create = new StringBuilder();
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"-- GOLD STAGING TABLE (Fabric Warehouse) [staging].[{tableName}] -- explicit landing for silver rows.");
        create.AppendLine($"-- Truncated + connector-APPENDED each run, then merged into [dbo].[{tableName}]. Explicitly typed");
        create.AppendLine("-- (NOT connector-inferred varchar(max)); created only if absent. No PK (not the system of record).");
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"IF OBJECT_ID('[staging].[{tableName}]') IS NULL");
        create.AppendLine($"CREATE TABLE [staging].[{tableName}]");
        create.AppendLine("(");
        var lines = BuildOrderedColumnLines(allColumns ?? columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            // Match silver nullability so the connector APPEND of a null FK surrogate doesn't fail.
            lines.Add($"    , [{sk.OutputName}] {SurrogateSkType(allColumns ?? columns, sk.Columns)} {(sk.IsPrimaryKey ? "NOT NULL" : "NULL")}");
        }
        create.AppendLine(string.Join(Environment.NewLine, lines));
        create.AppendLine(");");
        return new[]
        {
            "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');",
            create.ToString()
        };
    }

    private static IReadOnlyList<string> BuildGoldMergeProc(string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey, IReadOnlyList<SilverSurrogate> surrogateKeys, IReadOnlyList<BronzeColumn> fullColumns, IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null)
    {
        var silverColumns = columns.Where(c => IsRowVersion(c.Name) || !IsBinaryType(c.SqlType)).ToList();
        var allColumns = new List<string> { SourceDbColumn, TableNameColumn };
        allColumns.AddRange(DataColumnNames(silverColumns));
        allColumns.AddRange(surrogateKeys.Select(sk => sk.OutputName));

        var keyColumns = new List<string> { SourceDbColumn };
        keyColumns.AddRange(primaryKey.Select(DestColumnName));
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        var updateColumns = allColumns.Where(c => !keySet.Contains(c)).ToList();

        var gold = $"[dbo].[{tableName}]";
        var staging = $"[staging].[{tableName}]";
        var logTable = $"[dbo].[{GoldMergeLogTable}]";
        var tableLiteral = QuoteLiteral(tableName);

        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- GOLD MERGE [staging].[{tableName}_MergeWH] (Fabric Warehouse) -- folds [staging].[{tableName}] into [dbo].[{tableName}].");
        sb.AppendLine($"-- The pipeline Copies [silver].[{tableName}] (Fabric SQL DB, live) into [staging].[{tableName}], then EXECs this.");
        sb.AppendLine("-- Warehouse-LOCAL read of staging (no cross-DB, no mirror lag). Upsert on [SourceDB] + the source key,");
        sb.AppendLine("-- guarded by SourceTS (newer wins). TRY/CATCH: writes one [dbo].[_GoldMergeLog] row per run");
        sb.AppendLine("-- (inserted/updated/deleted + timing); on error it logs ERROR_MESSAGE() then re-throws.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"CREATE OR ALTER PROCEDURE [staging].[{tableName}_MergeWH]");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine();
        sb.AppendLine("    DECLARE @StartUtc datetime2(3) = SYSUTCDATETIME();");
        sb.AppendLine("    DECLARE @EndUtc datetime2(3);");
        sb.AppendLine("    DECLARE @Staged bigint = 0, @Inserted bigint = 0, @Updated bigint = 0, @Deleted bigint = 0;");
        sb.AppendLine();
        sb.AppendLine("    BEGIN TRY");
        sb.AppendLine($"        SELECT @Staged = COUNT(*) FROM {staging};");
        sb.AppendLine();

        if (keyColumns.Count == 1)
        {
            sb.AppendLine("        -- No source primary key (lookup): replace the whole table from staging. Delete + insert is not");
            sb.AppendLine("        -- wrapped in a transaction (matches the load pattern); a mid-way failure is logged and re-thrown.");
            sb.AppendLine($"        DELETE FROM {gold};");
            sb.AppendLine("        SET @Deleted = @@ROWCOUNT;");
            sb.AppendLine();
            sb.AppendLine($"        INSERT INTO {gold}");
            sb.AppendLine("        (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "        "));
            sb.AppendLine("        )");
            sb.AppendLine("        SELECT");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"src.[{c}]"), "        "));
            sb.AppendLine($"        FROM {staging} AS src;");
            sb.AppendLine("        SET @Inserted = @@ROWCOUNT;");
        }
        else
        {
            var joinOn = string.Join(Environment.NewLine + "           AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]"));
            var inlineOn = string.Join(" AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]"));

            sb.AppendLine("        -- Count the change set up front with the merge's own predicates (no reliance on MERGE ... OUTPUT).");
            if (updateColumns.Count > 0)
            {
                sb.AppendLine("        SELECT @Updated = COUNT(*)");
                sb.AppendLine($"        FROM {staging} AS src");
                sb.AppendLine($"        INNER JOIN {gold} AS tgt ON {inlineOn}");
                sb.AppendLine("        WHERE src.[SourceTS] > tgt.[SourceTS];");
            }
            sb.AppendLine("        SELECT @Inserted = COUNT(*)");
            sb.AppendLine($"        FROM {staging} AS src");
            sb.AppendLine($"        WHERE NOT EXISTS (SELECT 1 FROM {gold} AS tgt WHERE {inlineOn});");
            sb.AppendLine();

            sb.AppendLine($"        MERGE {gold} AS tgt");
            sb.AppendLine($"        USING {staging} AS src");
            sb.AppendLine("           ON  " + joinOn);
            if (updateColumns.Count > 0)
            {
                sb.AppendLine("        WHEN MATCHED AND src.[SourceTS] > tgt.[SourceTS] THEN");
                sb.AppendLine("            UPDATE SET");
                sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"tgt.[{c}] = src.[{c}]", keySet), "                "));
            }
            sb.AppendLine("        WHEN NOT MATCHED BY TARGET THEN");
            sb.AppendLine("            INSERT");
            sb.AppendLine("            (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "        "));
            sb.AppendLine("            )");
            sb.AppendLine("            VALUES");
            sb.AppendLine("            (");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"src.[{c}]"), "        "));
            sb.AppendLine("            );");
        }

        sb.AppendLine();
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: true)));
        sb.AppendLine("    END TRY");
        sb.AppendLine("    BEGIN CATCH");
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: false)));
        sb.AppendLine();
        sb.AppendLine("        THROW;  -- re-raise so the Fabric pipeline sees the failure");
        sb.AppendLine("    END CATCH;");
        sb.AppendLine("END;");
        return SilverProcBatches(sb.ToString());
    }

    // The silver->gold MERGE as a BARE statement (keyless lookup => DELETE + INSERT), for the lakehouse NOTEBOOK to run on
    // the warehouse via notebookutils.data -- no proc, no logging (unlike BuildGoldMergeProc). Explicit columns (warehouse
    // T-SQL has no SET */INSERT *). Upsert on [SourceDB] + the source key, SourceTS-guarded (newer wins); a keyless lookup
    // table is replaced wholesale. Returns one statement (MERGE) or two (DELETE then INSERT) -- the notebook runs them in order.
    public static IReadOnlyList<string> BuildGoldMergeStatement(
        string tableName, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys, IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null)
    {
        var silverColumns = columns.Where(c => IsRowVersion(c.Name) || !IsBinaryType(c.SqlType)).ToList();
        var allColumns = new List<string> { SourceDbColumn, TableNameColumn };
        allColumns.AddRange(DataColumnNames(silverColumns));
        allColumns.AddRange(surrogateKeys.Select(sk => sk.OutputName));

        var keyColumns = new List<string> { SourceDbColumn };
        keyColumns.AddRange(primaryKey.Select(DestColumnName));
        var keySet = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        var updateColumns = allColumns.Where(c => !keySet.Contains(c)).ToList();

        var gold = $"[dbo].[{tableName}]";
        var staging = $"[staging].[{tableName}]";

        // Keyless lookup: replace the whole table from staging (DELETE then INSERT, run in order).
        if (keyColumns.Count == 1)
        {
            var insert = new StringBuilder();
            insert.AppendLine($"INSERT INTO {gold}");
            insert.AppendLine("(");
            insert.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "    "));
            insert.AppendLine(")");
            insert.AppendLine("SELECT");
            insert.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"src.[{c}]"), "    "));
            insert.Append($"FROM {staging} AS src;");
            return new[] { $"DELETE FROM {gold};", insert.ToString() };
        }

        var joinOn = string.Join(Environment.NewLine + "   AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]"));
        var sb = new StringBuilder();
        sb.AppendLine($"MERGE {gold} AS tgt");
        sb.AppendLine($"USING {staging} AS src");
        sb.AppendLine("   ON  " + joinOn);
        if (updateColumns.Count > 0)
        {
            sb.AppendLine("WHEN MATCHED AND src.[SourceTS] > tgt.[SourceTS] THEN");
            sb.AppendLine("    UPDATE SET");
            sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"tgt.[{c}] = src.[{c}]", keySet), "        "));
        }
        sb.AppendLine("WHEN NOT MATCHED BY TARGET THEN");
        sb.AppendLine("    INSERT");
        sb.AppendLine("    (");
        sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"[{c}]"), "    "));
        sb.AppendLine("    )");
        sb.AppendLine("    VALUES");
        sb.AppendLine("    (");
        sb.AppendLine(RenderColEntries(ProcColumnEntries(fullColumns, excluded, surrogateKeys, c => $"src.[{c}]"), "    "));
        sb.Append("    );");
        return new[] { sb.ToString() };
    }

    // The one-per-line merge-log INSERT (TableName + inserted/updated/deleted + timing), shared by the gold AND silver
    // merge procs' success + catch paths. The @Inserted/@Updated/@Deleted/@Staged/@StartUtc/@EndUtc variables are
    // declared by each proc; only the target log table differs.
    private static IEnumerable<string> MedallionMergeLogInsertLines(string logTable, string tableLiteral, bool succeeded) => new[]
    {
        $"        INSERT INTO {logTable}",
        "        (",
        "              [TableName]",
        "            , [Inserted]",
        "            , [Updated]",
        "            , [Deleted]",
        "            , [RowsStaged]",
        "            , [StartUtc]",
        "            , [EndUtc]",
        "            , [DurationSeconds]",
        "            , [Succeeded]",
        "            , [ErrorMessage]",
        "        )",
        "        VALUES",
        "        (",
        $"              {tableLiteral}",
        $"            , {(succeeded ? "@Inserted" : "0")}",
        $"            , {(succeeded ? "@Updated" : "0")}",
        $"            , {(succeeded ? "@Deleted" : "0")}",
        "            , @Staged",
        "            , @StartUtc",
        "            , @EndUtc",
        "            , DATEDIFF(SECOND, @StartUtc, @EndUtc)",
        $"            , {(succeeded ? "1" : "0")}",
        $"            , {(succeeded ? "NULL" : "ERROR_MESSAGE()")}",
        "        );"
    };

    // varchar width for a surrogate key column: the SourceDB width (128) plus each composing column's rendered width.
    private static string SurrogateSkType(IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> keyColumns)
    {
        var keyTypes = keyColumns.Select(k => ResolvedTypeOf(columns, k)).ToList();
        return $"varchar({SurrogateKeyBuilder.BuildLength(128, keyTypes)})";
    }

    private static string ResolvedTypeOf(IReadOnlyList<BronzeColumn> columns, string columnName)
    {
        var column = columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
        return column?.SqlType ?? "varchar(128)";
    }

    /// <summary>Maps a source INFORMATION_SCHEMA type to a Fabric-supported type. Fabric varchar/char is UTF-8 BYTE
    /// length, so a source string column must be sized for the bytes its data takes once round-tripped through UTF-8:
    /// legacy code-page varchar (Excede is cp1252: ASCII = 1 byte, accented Latin = 2) tops out ~2 bytes/char, so x2;
    /// Unicode nvarchar can reach 4-byte supplementary-plane chars, so x4 (both cap at 8000 -> max). money and the
    /// datetime family are normalized. Lives here because the bronze/silver column definitions depend on it.</summary>
    public static string MapFabricType(string dataType, int? charLen, byte? numPrecision, int? numScale, short? datePrecision)
    {
        var t = (dataType ?? "").ToLowerInvariant();
        string Len() => charLen is null or -1 ? "max" : charLen.Value.ToString(CultureInfo.InvariantCulture);
        string Utf8VarLen(int factor)
        {
            if (charLen is null or -1) return "max";
            var bytes = charLen.Value * factor;
            return bytes > 8000 ? "max" : bytes.ToString(CultureInfo.InvariantCulture);
        }
        string Utf8CharLen(int factor)
        {
            if (charLen is null or -1) return "8000";
            var bytes = charLen.Value * factor;
            return (bytes > 8000 ? 8000 : bytes).ToString(CultureInfo.InvariantCulture);
        }
        return t switch
        {
            "varchar" => $"varchar({Utf8VarLen(2)})",
            "nvarchar" => $"varchar({Utf8VarLen(4)})",
            "char" => $"char({Utf8CharLen(2)})",
            "nchar" => $"char({Utf8CharLen(4)})",
            "varbinary" => $"varbinary({Len()})",
            "binary" => $"binary({Len()})",
            "text" or "ntext" => "varchar(max)",
            "datetime" or "smalldatetime" => "datetime2(6)",
            "datetime2" => $"datetime2({datePrecision ?? 6})",
            "datetimeoffset" => $"datetimeoffset({datePrecision ?? 6})",
            "time" => $"time({datePrecision ?? 6})",
            "money" => "decimal(19,4)",
            "smallmoney" => "decimal(10,4)",
            "decimal" or "numeric" => $"decimal({numPrecision ?? 18},{numScale ?? 0})",
            _ => t
        };
    }

    // Widen a RENDERED native type ("datetime", "varchar(50)", "decimal(18,2)") to the Fabric Warehouse type via
    // MapFabricType. Gold is a Warehouse (rejects datetime, uses byte-length varchar); silver/bronze are the Fabric
    // SQL DB and keep native types, so this is gold-only. Parses the width/precision back out of the rendered string.
    private static string ToWarehouseType(string nativeType)
    {
        var lower = (nativeType ?? "").Trim().ToLowerInvariant();
        var baseName = lower;
        int? charLen = null;
        byte? precision = null;
        int? scale = null;
        var paren = lower.IndexOf('(');
        if (paren >= 0)
        {
            baseName = lower.Substring(0, paren).Trim();
            var args = lower.Substring(paren + 1).TrimEnd(')').Split(',');
            var first = args[0].Trim();
            if (baseName is "decimal" or "numeric")
            {
                if (byte.TryParse(first, out var p))
                {
                    precision = p;
                }

                if (args.Length > 1 && int.TryParse(args[1].Trim(), out var s))
                {
                    scale = s;
                }
            }
            else
            {
                charLen = first == "max" ? -1 : (int.TryParse(first, out var n) ? n : (int?)null);
            }
        }

        return MapFabricType(baseName, charLen, precision, scale, null);
    }

    // A proc is created in the current database, so prepend a USE batch (CREATE OR ALTER PROCEDURE must be the
    // first statement in its own batch). When no database is known, emit the proc batch alone.
    private static IReadOnlyList<string> BatchesWithUse(string database, IReadOnlyList<string> procLines)
    {
        var proc = string.Join(Environment.NewLine, procLines);
        // All procs live in the staging schema; ship the schema guard as its own batch before the CREATE (which must
        // be first in its batch). Runs in the USE'd database.
        const string stagingGuard = "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');";
        return string.IsNullOrWhiteSpace(database)
            ? new[] { stagingGuard, proc }
            : new[] { $"USE {QuoteId(database)};", stagingGuard, proc };
    }

    private static string QualifiedTable(string database, string tableName) =>
        string.IsNullOrWhiteSpace(database)
            ? $"[dbo].[{tableName}]"
            : $"{QuoteId(database)}.[dbo].[{tableName}]";

    private static string QuoteId(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    private static string QuoteLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    // One column per line (10-space lead, 8-space comma continuation) so a wide INSERT/SELECT/VALUES column list reads
    // top-to-bottom instead of as one very long, horizontally-scrolling line. Used by the merge-proc generators.
    private static string ColumnLines(IEnumerable<string> columns) =>
        "          " + string.Join(Environment.NewLine + "        , ", columns);

    // Renders ordered column-list ENTRIES to comma-prefixed lines: an active entry gets ", <text>" (the first omits the
    // comma); an excluded entry becomes a commented "--, [name] -- reason" row IN PLACE (parse-safe -- the comma is inside
    // the comment, so it never affects the live SQL). `indent` precedes the comma/comment.
    private static string RenderColEntries(IEnumerable<(bool Excluded, string Text, string? Note)> entries, string indent)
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
                var reason = string.IsNullOrWhiteSpace(note) ? "" : "  -- " + note.Replace("\r", " ").Replace("\n", " ").Trim();
                sb.Append($"{indent}--, [{text}]{reason}");
            }
            else
            {
                sb.Append(first ? $"{indent}  {text}" : $"{indent}, {text}");
                first = false;
            }
        }
        return sb.ToString();
    }

    // Ordered column-list entries over the FULL source order for a proc: conformed [SourceDB]/[TableName], then each source
    // column IN ORIGINAL POSITION (included -> fmt(destName) + its flag sibling; excluded/binary -> a commented row with
    // its reason), then the surrogate keys. `keySkip` drops key columns from the ACTIVE output (UPDATE SET); excluded rows
    // are never skipped. So an unchecked column is documented in place -- same ordering as the silver/gold table DDLs.
    private static IEnumerable<(bool Excluded, string Text, string? Note)> ProcColumnEntries(
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        Func<string, string> fmt,
        ISet<string>? keySkip = null)
    {
        var notes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (excluded is not null)
        {
            foreach (var (col, note) in excluded)
            {
                notes[col.Name] = note;
            }
        }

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
            if (notes.ContainsKey(col.Name) || (!IsRowVersion(col.Name) && IsBinaryType(col.SqlType)))
            {
                notes.TryGetValue(col.Name, out var note);
                entries.Add((true, col.Name, note));
            }
            else
            {
                var dest = DestColumnName(col.Name);
                AddActive(dest);
                if (FlagSibling(col) is { } sibling)
                {
                    AddActive(sibling.OutputName);
                }
            }
        }
        foreach (var sk in surrogateKeys)
        {
            AddActive(sk.OutputName);
        }
        return entries;
    }

    // The silver MERGE/replace SELECT list entries in source order: src.[col] and (for a flag) its decode CASE, excluded
    // columns commented in place, then each surrogate key's full build expression. Unlike the stored-column lists, this
    // COMPUTES the flag siblings and the surrogate keys from the bronze source.
    private static IEnumerable<(bool Excluded, string Text, string? Note)> SilverSelectEntries(
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<BronzeColumn> resolveColumns)
    {
        var notes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (excluded is not null)
        {
            foreach (var (col, note) in excluded)
            {
                notes[col.Name] = note;
            }
        }

        var entries = new List<(bool, string, string?)>
        {
            (false, $"src.[{SourceDbColumn}]", null),
            (false, $"src.[{TableNameColumn}]", null)
        };
        foreach (var col in fullColumns)
        {
            if (notes.ContainsKey(col.Name) || (!IsRowVersion(col.Name) && IsBinaryType(col.SqlType)))
            {
                notes.TryGetValue(col.Name, out var note);
                entries.Add((true, col.Name, note));
            }
            else
            {
                var dest = DestColumnName(col.Name);
                entries.Add((false, $"src.[{dest}]", null));
                if (FlagSibling(col) is { } sibling)
                {
                    entries.Add((false, FlagCaseExpr(dest, sibling), null));
                }
            }
        }
        foreach (var sk in surrogateKeys)
        {
            var keys = sk.Columns
                .Select(k => (Column: DestColumnName(k), ResolvedType: ResolvedTypeOf(resolveColumns, k)))
                .ToList();
            var skExpression = SurrogateKeyBuilder.BuildExpression($"src.[{SourceDbColumn}]", keys, c => $"src.[{c}]");
            entries.Add((false, $"{skExpression} AS [{sk.OutputName}]", null));
        }
        return entries;
    }

    private static string DestColumnName(string columnName) =>
        IsRowVersion(columnName) ? SourceTsColumn : columnName;

    // The one-per-line [_EtlMergeLog] INSERT (readable column list), shared by the load proc's success + catch paths.
    private static IEnumerable<string> MergeLogInsertLines(string logTable, string tableLiteral, bool succeeded) => new[]
    {
        $"    INSERT INTO {logTable}",
        "    (",
        "          [BronzeTableName]",
        "        , [Inserted]",
        "        , [Updated]",
        "        , [Total]",
        "        , [RunUtc]",
        "        , [DurationSeconds]",
        "        , [Succeeded]",
        "        , [ErrorMessage]",
        "    )",
        "    VALUES",
        "    (",
        $"          {tableLiteral}",
        "        , @RowsLoaded",
        "        , 0",
        "        , @RowsLoaded",
        "        , @StartUtc",
        "        , DATEDIFF(SECOND, @StartUtc, SYSUTCDATETIME())",
        $"        , {(succeeded ? "1" : "0")}",
        $"        , {(succeeded ? "NULL" : "ERROR_MESSAGE()")}",
        "    );"
    };

    // Column-definition lines for a silver/gold table, walking the FULL source list in ORIGINAL order: included columns
    // become real definitions; excluded ones (user-unchecked, plus binary LOBs) become commented-out lines carrying their
    // reason -- so every source column stays visible in its source position. `includedType` maps an included column to its
    // target type (native for silver, warehouse-mapped for gold); the rowversion always lands as [SourceTS] bigint.
    private static List<string> BuildOrderedColumnLines(
        IReadOnlyList<BronzeColumn> allColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded,
        Func<BronzeColumn, string> includedType)
    {
        var noteByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (excluded is not null)
        {
            foreach (var (col, note) in excluded)
            {
                noteByName[col.Name] = note;
            }
        }

        var lines = new List<string>
        {
            $"      [{SourceDbColumn}] {SourceDbType} NOT NULL",
            $"    , [{TableNameColumn}] {TableNameType} NOT NULL"
        };
        foreach (var col in allColumns)
        {
            // Binary LOBs never reach silver/gold even if not explicitly excluded; the rowversion is exempt.
            var isExcluded = noteByName.ContainsKey(col.Name)
                             || (!IsRowVersion(col.Name) && IsBinaryType(col.SqlType));
            if (isExcluded)
            {
                noteByName.TryGetValue(col.Name, out var note);
                var reason = string.IsNullOrWhiteSpace(note) ? "" : "  -- " + note.Replace("\r", " ").Replace("\n", " ").Trim();
                lines.Add($"    --, [{col.Name}] {col.SqlType}{reason}");
            }
            else
            {
                var name = DestColumnName(col.Name);
                var type = IsRowVersion(col.Name) ? "bigint" : includedType(col);
                lines.Add($"    , [{name}] {type} {(col.IsNullable ? "NULL" : "NOT NULL")}");

                // A flag column with a catalog decode gets a stored sibling right after it ([Name]_YN / [Name]_Value).
                if (FlagSibling(col) is { } sibling)
                {
                    lines.Add($"    , [{sibling.OutputName}] varchar({sibling.Width}) NULL   -- decoded from [{name}]");
                }
            }
        }
        return lines;
    }

    // ---- Flag decode (Y/N + labelled) siblings ----
    // A flag column carrying a catalog FlagDecode ("value=label;...") gets a decoded sibling placed right after it:
    // binary (2 pairs) -> [Name]_YN, else -> [Name]_Value. Silver COMPUTES it (CASE off the raw int); every other layer
    // (silver GetChanges, gold staging/table/merge) treats it as an ordinary stored column and carries it through.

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
            if (value.Length > 0 && label.Length > 0)   // blank labels (awaiting curation) aren't decodable
            {
                pairs.Add((value, label));
            }
        }

        return pairs;
    }

    // The decoded sibling for a flag column (output name, varchar width, value->label pairs), or null when it has no
    // usable decode.
    private static (string OutputName, int Width, List<(string Value, string Label)> Pairs)? FlagSibling(BronzeColumn column)
    {
        var pairs = ParseFlagDecode(column.FlagDecode);
        if (pairs.Count == 0)
        {
            return null;
        }

        var suffix = pairs.Count == 2 ? "_YN" : "_Value";
        var width = Math.Max(1, pairs.Max(p => p.Label.Length));
        return ($"{DestColumnName(column.Name)}{suffix}", width, pairs);
    }

    // The CASE that decodes a flag's raw value to its label, aliased to the sibling column name (silver merge only).
    private static string FlagCaseExpr(string sourceName, (string OutputName, int Width, List<(string Value, string Label)> Pairs) sibling)
    {
        var whens = string.Join(" ", sibling.Pairs.Select(p => $"WHEN {p.Value} THEN '{p.Label}'"));
        return $"CASE src.[{sourceName}] {whens} ELSE NULL END AS [{sibling.OutputName}]";
    }

    // Ordered data-column OUTPUT names: each column's dest name, then its decoded sibling when it has one. Used wherever
    // the silver/gold column list is assembled (merges, getchanges) so the sibling always sits next to its source.
    private static IEnumerable<string> DataColumnNames(IReadOnlyList<BronzeColumn> dataColumns)
    {
        foreach (var column in dataColumns)
        {
            yield return DestColumnName(column.Name);
            if (FlagSibling(column) is { } sibling)
            {
                yield return sibling.OutputName;
            }
        }
    }

    // Silver MERGE select expressions: the raw column, then (for a flag) the CASE that computes its decoded sibling.
    private static IEnumerable<string> SilverDataSelect(IReadOnlyList<BronzeColumn> dataColumns)
    {
        foreach (var column in dataColumns)
        {
            var dest = DestColumnName(column.Name);
            yield return $"src.[{dest}]";
            if (FlagSibling(column) is { } sibling)
            {
                yield return FlagCaseExpr(dest, sibling);
            }
        }
    }

    /// <summary>True for the Excede rowversion column (carried downstream as [SourceTS] bigint; exempt from binary exclusion).</summary>
    public static bool IsRowVersion(string columnName) =>
        string.Equals(columnName, RowVersionColumn, StringComparison.OrdinalIgnoreCase);

    // Binary LOBs/secrets (varbinary/binary/image: Password, Value, Picture/logo, CreditReport, InvoiceText) are
    // excluded from the silver layer -- they have no analytic value, the dictionary flags them "never surface", and
    // Fabric Warehouse can't implicitly convert the varbinary(max) it reads cross-DB (and rejects `image` outright).
    // They remain in bronze (the full raw copy). The rowversion is handled separately (bigint SourceTS) and is exempt.
    public static bool IsBinaryType(string sqlType)
    {
        var type = (sqlType ?? string.Empty).TrimStart().ToLowerInvariant();
        return type.StartsWith("varbinary", StringComparison.Ordinal)
            || type.StartsWith("binary", StringComparison.Ordinal)
            || type == "image";
    }
}
