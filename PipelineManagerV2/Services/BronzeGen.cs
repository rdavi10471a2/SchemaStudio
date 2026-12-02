using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PipelineManagerV2.Models;

namespace PipelineManagerV2.Services;

/// <summary>One generated object: a title + its SQL batches (split so CREATE OR ALTER PROCEDURE can be first in its batch).</summary>
public sealed record GeneratedArtifact(string Title, IReadOnlyList<string> Batches);

/// <summary>
/// Generates the DMS02 (Azure SQL MI, VVG_Bronze) bronze artifacts for one Excede source table: the landing table DDL,
/// the batch LOAD proc (TRUNCATE + per-ENABLED-source INSERT..SELECT, windowed by the chosen lookback, logged to
/// _EtlMergeLog), and the GetChanges proc (full snapshot read). [SourceDB]/[TableName] tag each row's origin; the Excede
/// rowversion [TS] lands as [SourceTS] bigint (the freshness key the downstream lakehouse merge compares on).
/// Lakehouse-only: no Fabric SQL DB / silver / gold T-SQL here -- silver is generated as a Spark notebook (LakehouseSparkGen).
/// </summary>
public static class BronzeGen
{
    private const string SourceDbColumn = "SourceDB";
    private const string SourceDbType = "varchar(128)";
    private const string TableNameColumn = "TableName";
    private const string TableNameType = "varchar(100)";
    private const string RowVersionColumn = "TS";
    private const string SourceTsColumn = "SourceTS";
    private const string SourceDbToken = "__SOURCE_DB__";
    private const string EtlMergeLogTable = "_EtlMergeLog";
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

    public static IReadOnlyList<GeneratedArtifact> Build(
        string database,
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey,
        string? dateColumn,
        string lookbackRange,
        ParentDateFilter? parentDate = null)
    {
        return new List<GeneratedArtifact>
        {
            new("Bronze table (DMS02)", new[] { BuildCreateTable(database, tableName, columns, primaryKey) }),
            new("Load proc (DMS02)", BuildLoadProc(database, tableName, columns, dateColumn, lookbackRange, parentDate)),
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
        sb.AppendLine("-- MERGEd into the Fabric lakehouse bronze downstream -- this table is staging, not the system of record.");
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

    // The conformed ([SourceDB]/[TableName]) + source column lines (rowversion lands as [SourceTS] bigint).
    // Caller adds the PK (or not) and the CREATE TABLE wrapper.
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

    private static IReadOnlyList<string> BuildLoadProc(string database, string tableName, IReadOnlyList<BronzeColumn> columns, string? dateColumn, string lookbackRange, ParentDateFilter? parentDate = null)
    {
        var target = QualifiedTable(database, tableName);
        var logTable = $"[dbo].[{EtlMergeLogTable}]";
        var tableLiteral = QuoteLiteral(tableName);

        // The per-source INSERT..SELECT, emitted once as a template; the source database is the sentinel token the
        // cursor REPLACEs per ReplicatedDBName. Every ' is doubled so the template survives as an nvarchar literal.
        var template = string.Join(Environment.NewLine, BuildExtractLines(target, tableName, columns, dateColumn, parentDate)).Replace("'", "''");

        var proc = new List<string>
        {
            "-- =============================================================================",
            $"-- LOAD PROC for the DMS02 bronze staging table {target}.",
            "-- Batch bronze load across every replicated Excede source: TRUNCATEs the staging table then loops the",
            "-- ENABLED [dbo].[_ReplicatedExcedeSources] rows, running one INSERT..SELECT per source (NO merge here --",
            "-- these rows are MERGEd into the Fabric lakehouse bronze downstream), retargeting the source database per",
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
    // @EffectiveFrom on that column; with no date column it loads the whole table and emits a commented-out WHERE hook.
    private static List<string> BuildExtractLines(string destinationTable, string tableName, IReadOnlyList<BronzeColumn> columns, string? dateColumn, ParentDateFilter? parentDate = null)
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
        if (parentDate is not null)
        {
            // Date-less child: window by joining the parent in the SAME source DB (child FK = parent PK, which is unique
            // so the straight INNER JOIN can't fan out) and filtering on the parent's date.
            lines.Add($"INNER JOIN [{SourceDbToken}].[dbo].[{parentDate.ParentTable}] AS par WITH (NOLOCK)");
            lines.Add($"    ON par.[{parentDate.ParentKeyColumn}] = {alias}.[{parentDate.ChildKeyColumn}]");
            lines.Add($"WHERE par.[{parentDate.ParentWindowDateColumn}] >= @EffectiveFrom");
        }
        else if (!string.IsNullOrWhiteSpace(dateColumn))
        {
            lines.Add($"WHERE {alias}.[{dateColumn}] >= @EffectiveFrom");
        }
        else
        {
            // No date column was chosen, so this loads the full table. The window param (@EffectiveFrom) is still
            // wired up above: to filter, JOIN {alias} to a table that carries a date and uncomment the WHERE,
            // pointing it at that column.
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
            "-- Returns the whole staging table as the change-set for the downstream lakehouse MERGE into bronze.",
            $"-- No params/filter: [{tableName}_Load] already truncated + reloaded staging, so the table IS the window.",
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

    // Relative lower-bound expression for the chosen lookback, evaluated by SQL Server at run time. Public so the gold
    // warehouse merge proc resolves its window with the EXACT same threshold logic (no duplicated date math).
    public static string BuildDateFilterThreshold(string range) => range switch
    {
        RangeNone => "CAST('19000101' AS date)",   // no window -- all history unless @FromDate is passed
        Range7 => "DATEADD(DAY, -7, CAST(GETDATE() AS date))",
        Range60 => "DATEADD(DAY, -60, CAST(GETDATE() AS date))",
        RangePriorMonth => "DATEADD(MONTH, DATEDIFF(MONTH, 0, GETDATE()) - 1, 0)",
        RangeCurrentMonth => "DATEADD(MONTH, DATEDIFF(MONTH, 0, GETDATE()), 0)",
        _ => "DATEADD(DAY, -30, CAST(GETDATE() AS date))" // Range30 (default)
    };

    // A proc is created in the current database, so prepend a USE batch (CREATE OR ALTER PROCEDURE must be the first
    // statement in its own batch). All procs live in the staging schema; ship the schema guard as its own batch.
    private static IReadOnlyList<string> BatchesWithUse(string database, IReadOnlyList<string> procLines)
    {
        var proc = string.Join(Environment.NewLine, procLines);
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

    /// <summary>True for the Excede rowversion column (carried downstream as [SourceTS] bigint; exempt from binary exclusion).</summary>
    public static bool IsRowVersion(string columnName) =>
        string.Equals(columnName, RowVersionColumn, StringComparison.OrdinalIgnoreCase);

    /// <summary>Binary LOBs/secrets (varbinary/binary/image) are excluded from silver -- no analytic value and the engine
    /// can't implicitly convert them. They remain in bronze (the full raw copy). The rowversion is exempt (bigint SourceTS).</summary>
    public static bool IsBinaryType(string sqlType)
    {
        var type = (sqlType ?? string.Empty).TrimStart().ToLowerInvariant();
        return type.StartsWith("varbinary", StringComparison.Ordinal)
            || type.StartsWith("binary", StringComparison.Ordinal)
            || type == "image";
    }
}
