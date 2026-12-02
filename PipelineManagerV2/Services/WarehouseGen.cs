using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using PipelineManagerV2.Models;
using SchemaStudio.Data;

namespace PipelineManagerV2.Services;

/// <summary>
/// Generates the GOLD / Fabric Warehouse artifacts for one Excede source table (the lakehouse-medallion gold hop):
///  - Gold staging table : [staging].[&lt;t&gt;] -- explicit warehouse-typed landing mirror of silver, no PK; TRUNCATE+load each run.
///  - Gold table         : [dbo].[&lt;t&gt;]     -- CREATE-IF-ABSENT serving copy of silver (history preserved), warehouse-typed,
///                         PK added separately as NONCLUSTERED NOT ENFORCED only when absent (Fabric Warehouse rejects inline/CLUSTERED PK).
///  - Gold merge proc    : [staging].[&lt;t&gt;_MergeWH] -- SourceTS-guarded MERGE (keyless lookup =&gt; DELETE + INSERT) of
///                         [staging].[&lt;t&gt;] into [dbo].[&lt;t&gt;], one [dbo].[_GoldMergeLog] row per run via TRY/CATCH, THROW on error.
/// Self-contained port of the v1 gold generators. 2-part names (the catalog is the warehouse connection -- no USE, no 3-part).
/// Surrogate-key columns match silver nullability: the PK surrogate is NOT NULL, FK surrogates are NULL. Reuses
/// <see cref="BronzeGen.IsRowVersion"/>/<see cref="BronzeGen.IsBinaryType"/> and <see cref="SurrogateKeyBuilder.BuildLength"/>.
/// </summary>
public static class WarehouseGen
{
    private const string SourceDbColumn = "SourceDB";
    private const string SourceDbType = "varchar(128)";
    private const string TableNameColumn = "TableName";
    private const string TableNameType = "varchar(100)";
    private const string RowVersionColumn = "TS";
    private const string SourceTsColumn = "SourceTS";
    private const string GoldMergeLogTable = "_GoldMergeLog";

    public static IReadOnlyList<GeneratedArtifact> Build(
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)> excluded,
        string? dateColumn = null,
        string lookbackRange = "none",
        bool goldDropCreate = false)
        => new List<GeneratedArtifact>
        {
            new("Gold staging table (Warehouse)", BuildGoldStagingTable(tableName, columns, surrogateKeys, excluded)),
            new("Gold table (Warehouse)", BuildGoldTable(tableName, columns, primaryKey, surrogateKeys, excluded, goldDropCreate)),
            new("Gold merge proc (Warehouse)", BuildGoldMergeProc(tableName, columns, primaryKey, surrogateKeys, columns, excluded, dateColumn, lookbackRange))
        };

    // Explicit STAGING table for the gold hop: [staging].[<t>] in the Fabric Warehouse, DROP+CREATE, NO PK. Same explicit
    // warehouse-typed columns as gold (a landing mirror of silver); TRUNCATED + loaded each run, then merged into [dbo].[<t>].
    // First batch ensures the staging schema (its own batch), then the table DDL.
    private static IReadOnlyList<string> BuildGoldStagingTable(
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- GOLD STAGING TABLE (Fabric Warehouse) [staging].[{tableName}] -- Copy landing for silver rows.");
        sb.AppendLine($"-- The pipeline Copies [silver].[{tableName}] (live) into here; [staging].[{tableName}_MergeWH]");
        sb.AppendLine($"-- then folds it into [dbo].[{tableName}]. Truncate+load each run -- no PK, not the system of record.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"DROP TABLE IF EXISTS [staging].[{tableName}];");
        sb.AppendLine($"CREATE TABLE [staging].[{tableName}]");
        sb.AppendLine("(");
        // Same column layout as the gold table (warehouse types): source columns in original order, excluded/binary ones
        // commented-out in place with their note, then the surrogate keys -- so the excluded columns are visible here too.
        var lines = BuildOrderedColumnLines(columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            // Match silver/gold nullability: PK surrogate NOT NULL, FK surrogates NULL (they null-propagate when unset).
            lines.Add($"    , [{sk.OutputName}] {SurrogateSkType(columns, sk.Columns)} {(sk.IsPrimaryKey ? "NOT NULL" : "NULL")}");
        }
        sb.AppendLine(string.Join(Environment.NewLine, lines));
        sb.AppendLine(");");
        return new[]
        {
            "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');",
            sb.ToString()
        };
    }

    // GOLD TABLE for the lakehouse medallion: [dbo].[<t>] in the Fabric Warehouse, CREATE-IF-ABSENT so the upserted gold
    // history is preserved (gold is the serving system of record). Full explicit warehouse-typed columns: a serving copy of
    // silver (conformed [SourceDB]/[TableName] lead + source columns in order + flag decodes + surrogate keys). The PK is a
    // separate NONCLUSTERED NOT ENFORCED constraint, added only if the table has none yet.
    private static IReadOnlyList<string> BuildGoldTable(
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        bool goldDropCreate = false)
    {
        var create = new StringBuilder();
        create.AppendLine("-- =============================================================================");
        create.AppendLine($"-- GOLD TABLE (Fabric Warehouse) [dbo].[{tableName}] -- the gold serving layer (copy of silver).");
        if (goldDropCreate)
        {
            create.AppendLine($"-- REBUILD MODE: DROPPED + RECREATED each deploy (bootstrapping). [staging].[{tableName}_MergeWH] reloads it from");
            create.AppendLine($"-- [staging].[{tableName}] -> [dbo].[{tableName}] (SourceTS-guarded). Gold is derived from silver, so the drop is a");
            create.AppendLine("-- rebuild, not data loss -- but accumulated gold-only history is discarded. Warehouse dialect: byte-varchar");
            create.AppendLine("-- types; the PK is added separately as NONCLUSTERED NOT ENFORCED.");
        }
        else
        {
            create.AppendLine("-- CREATED ONLY IF ABSENT so the upserted gold history is preserved; [staging].[" + tableName + "_MergeWH] merges");
            create.AppendLine($"-- [staging].[{tableName}] -> [dbo].[{tableName}] (SourceTS-guarded). Warehouse dialect: byte-varchar");
            create.AppendLine("-- types; the PK is added separately as NONCLUSTERED NOT ENFORCED (only if the table has none yet).");
        }
        create.AppendLine("-- =============================================================================");
        if (goldDropCreate)
        {
            create.AppendLine($"DROP TABLE IF EXISTS [dbo].[{tableName}];");
        }
        else
        {
            create.AppendLine($"IF OBJECT_ID('[dbo].[{tableName}]') IS NULL");
        }
        create.AppendLine($"CREATE TABLE [dbo].[{tableName}]");
        create.AppendLine("(");
        var goldLines = BuildOrderedColumnLines(columns, excluded, c => ToWarehouseType(c.SqlType));
        foreach (var sk in surrogateKeys)
        {
            // Match silver: PK surrogate NOT NULL, FK surrogates NULL (they null-propagate when the FK is unset).
            goldLines.Add($"    , [{sk.OutputName}] {SurrogateSkType(columns, sk.Columns)} {(sk.IsPrimaryKey ? "NOT NULL" : "NULL")}");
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

    // GOLD MERGE [staging].[<t>_MergeWH] (Fabric Warehouse) -- folds [staging].[<t>] into [dbo].[<t>]. Warehouse-LOCAL read of
    // staging (no cross-DB, no mirror lag). Upsert on [SourceDB] + the source key, guarded by SourceTS (newer wins); a keyless
    // lookup table is replaced wholesale (DELETE + INSERT). TRY/CATCH: one [dbo].[_GoldMergeLog] row per run; THROW on error.
    private static IReadOnlyList<string> BuildGoldMergeProc(
        string tableName,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverSurrogate> surrogateKeys,
        IReadOnlyList<BronzeColumn> fullColumns,
        IReadOnlyList<(BronzeColumn Column, string? Note)>? excluded = null,
        string? dateColumn = null,
        string lookbackRange = "none")
    {
        var silverColumns = columns.Where(c => BronzeGen.IsRowVersion(c.Name) || !BronzeGen.IsBinaryType(c.SqlType)).ToList();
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

        // When a date column is chosen the merge considers only the windowed slice of staging (same @AllTime/@FromDate
        // window as the DMS02 load and the bronze->silver merge); with no date column the full staged set is merged and
        // SourceTS alone discriminates. @Staged below still counts the full landed set for the log.
        var hasDate = !string.IsNullOrWhiteSpace(dateColumn);
        var mergeSource = hasDate
            ? $"(SELECT * FROM {staging} WHERE [{DestColumnName(dateColumn!)}] >= @EffectiveFrom)"
            : staging;

        var sb = new StringBuilder();
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"-- GOLD MERGE [staging].[{tableName}_MergeWH] (Fabric Warehouse) -- folds [staging].[{tableName}] into [dbo].[{tableName}].");
        sb.AppendLine($"-- The pipeline Copies [goldstaging].[{tableName}] (live) into [staging].[{tableName}], then EXECs this.");
        sb.AppendLine("-- Warehouse-LOCAL read of staging (no cross-DB, no mirror lag). Upsert on [SourceDB] + the source key,");
        sb.AppendLine("-- guarded by SourceTS (newer wins). TRY/CATCH: writes one [dbo].[_GoldMergeLog] row per run");
        sb.AppendLine("-- (inserted/updated/deleted + timing); on error it logs ERROR_MESSAGE() then re-throws.");
        sb.AppendLine("-- =============================================================================");
        sb.AppendLine($"CREATE OR ALTER PROCEDURE [staging].[{tableName}_MergeWH]");
        sb.AppendLine("    @AllTime  bit  = 0,     -- 1 = ignore the window, merge all staged rows (pipeline sets this)");
        sb.AppendLine("    @FromDate date = NULL   -- explicit start date; NULL falls back to the selected lookback");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine();
        sb.AppendLine("    DECLARE @StartUtc datetime2(3) = SYSUTCDATETIME();");
        sb.AppendLine("    DECLARE @EndUtc datetime2(3);");
        sb.AppendLine("    DECLARE @Staged bigint = 0, @Inserted bigint = 0, @Updated bigint = 0, @Deleted bigint = 0;");
        sb.AppendLine();
        sb.AppendLine("    -- Resolve the effective window once: @AllTime wins, then @FromDate, then the selected lookback.");
        sb.AppendLine("    DECLARE @EffectiveFrom date =");
        sb.AppendLine("        CASE WHEN @AllTime = 1 THEN CAST('19000101' AS date)");
        sb.AppendLine($"             ELSE ISNULL(@FromDate, {BronzeGen.BuildDateFilterThreshold(lookbackRange)}) END;");
        sb.AppendLine();
        sb.AppendLine("    BEGIN TRY");
        sb.AppendLine($"        SELECT @Staged = COUNT(*) FROM {staging};");
        sb.AppendLine();

        if (keyColumns.Count == 1)
        {
            sb.AppendLine("        -- No source primary key (lookup): replace the whole table from staging. The DELETE + INSERT is");
            sb.AppendLine("        -- wrapped in a transaction so a mid-way failure rolls back -- the target is never left emptied.");
            sb.AppendLine("        BEGIN TRANSACTION;");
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
            sb.AppendLine("        COMMIT TRANSACTION;");
        }
        else
        {
            var joinOn = string.Join(Environment.NewLine + "           AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]"));
            var inlineOn = string.Join(" AND ", keyColumns.Select(k => $"tgt.[{k}] = src.[{k}]"));

            sb.AppendLine("        -- Count the change set up front with the merge's own predicates (no reliance on MERGE ... OUTPUT).");
            sb.AppendLine("        -- src is the date-windowed slice of staging when a date column exists (full staging otherwise).");
            if (updateColumns.Count > 0)
            {
                sb.AppendLine("        SELECT @Updated = COUNT(*)");
                sb.AppendLine($"        FROM {mergeSource} AS src");
                sb.AppendLine($"        INNER JOIN {gold} AS tgt ON {inlineOn}");
                sb.AppendLine("        WHERE src.[SourceTS] > tgt.[SourceTS];");
            }
            sb.AppendLine("        SELECT @Inserted = COUNT(*)");
            sb.AppendLine($"        FROM {mergeSource} AS src");
            sb.AppendLine($"        WHERE NOT EXISTS (SELECT 1 FROM {gold} AS tgt WHERE {inlineOn});");
            sb.AppendLine();

            sb.AppendLine("        BEGIN TRANSACTION;");
            sb.AppendLine($"        MERGE {gold} AS tgt");
            sb.AppendLine($"        USING {mergeSource} AS src");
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
            sb.AppendLine("        COMMIT TRANSACTION;");
        }

        sb.AppendLine();
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: true)));
        sb.AppendLine("    END TRY");
        sb.AppendLine("    BEGIN CATCH");
        sb.AppendLine("        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;");
        sb.AppendLine("        SET @EndUtc = SYSUTCDATETIME();");
        sb.AppendLine(string.Join(Environment.NewLine, MedallionMergeLogInsertLines(logTable, tableLiteral, succeeded: false)));
        sb.AppendLine();
        sb.AppendLine("        THROW;  -- re-raise so the Fabric pipeline sees the failure");
        sb.AppendLine("    END CATCH;");
        sb.AppendLine("END;");
        return ProcBatches(sb.ToString());
    }

    // CREATE OR ALTER PROCEDURE must be first in its own batch, so the staging-schema guard ships as a prior batch.
    private static IReadOnlyList<string> ProcBatches(string procText) => new[]
    {
        "IF SCHEMA_ID('staging') IS NULL EXEC('CREATE SCHEMA [staging];');",
        procText
    };

    // The one-per-line merge-log INSERT (TableName + inserted/updated/deleted + timing) for the gold merge proc's success +
    // catch paths. The @Inserted/@Updated/@Deleted/@Staged/@StartUtc/@EndUtc variables are declared by the proc.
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

    // varchar width for a surrogate key column: the SourceDB width (128) plus each composing column's rendered width,
    // rounded UP to the next multiple of 10. The rounding is GOLD-LOCAL (it wraps the result of the shared
    // SurrogateKeyBuilder.BuildLength rather than changing it) so BVC/silver key lengths are untouched; it is applied
    // uniformly to PK and FK surrogates so the same logical key keeps an identical width wherever it appears (a PK on
    // its own table, an FK on a child table) and the joins stay type-aligned.
    private static string SurrogateSkType(IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> keyColumns)
    {
        var keyTypes = keyColumns.Select(k => ResolvedTypeOf(columns, k)).ToList();
        return $"varchar({RoundUpToTen(SurrogateKeyBuilder.BuildLength(128, keyTypes))})";
    }

    // Rounds a surrogate-key varchar length up to the next multiple of 10 (minimum 10), capped at the Fabric 8000-byte
    // varchar limit. The headroom keeps key widths stable and aligned across tables as component types shift slightly.
    private static int RoundUpToTen(int length)
    {
        if (length <= 0)
        {
            return 10;
        }

        var rounded = ((length + 9) / 10) * 10;
        return rounded > 8000 ? 8000 : rounded;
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
    /// datetime family are normalized.</summary>
    private static string MapFabricType(string dataType, int? charLen, byte? numPrecision, int? numScale, short? datePrecision)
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
    // MapFabricType. Gold is a Warehouse (rejects datetime, uses byte-length varchar). Parses the width/precision back
    // out of the rendered string.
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

    private static string QuoteLiteral(string value) => "'" + value.Replace("'", "''") + "'";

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
    // are never skipped. So an unchecked column is documented in place -- same ordering as the gold table DDL.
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
            if (notes.ContainsKey(col.Name) || (!BronzeGen.IsRowVersion(col.Name) && BronzeGen.IsBinaryType(col.SqlType)))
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

    private static string DestColumnName(string columnName) =>
        BronzeGen.IsRowVersion(columnName) ? SourceTsColumn : columnName;

    // Column-definition lines for a gold/staging table, walking the FULL source list in ORIGINAL order: included columns
    // become real definitions; excluded ones (user-unchecked, plus binary LOBs) become commented-out lines carrying their
    // reason -- so every source column stays visible in its source position. `includedType` maps an included column to its
    // target (warehouse-mapped) type; the rowversion always lands as [SourceTS] bigint.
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
            // Binary LOBs never reach gold even if not explicitly excluded; the rowversion is exempt.
            var isExcluded = noteByName.ContainsKey(col.Name)
                             || (!BronzeGen.IsRowVersion(col.Name) && BronzeGen.IsBinaryType(col.SqlType));
            if (isExcluded)
            {
                noteByName.TryGetValue(col.Name, out var note);
                var reason = string.IsNullOrWhiteSpace(note) ? "" : "  -- " + note.Replace("\r", " ").Replace("\n", " ").Trim();
                lines.Add($"    --, [{col.Name}] {col.SqlType}{reason}");
            }
            else
            {
                var name = DestColumnName(col.Name);
                var type = BronzeGen.IsRowVersion(col.Name) ? "bigint" : includedType(col);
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
    // binary (2 pairs) -> [Name]_YN, else -> [Name]_Value. Gold carries it through as an ordinary stored column.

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

    // Ordered data-column OUTPUT names: each column's dest name, then its decoded sibling when it has one. Used wherever
    // the gold column list is assembled (merge) so the sibling always sits next to its source.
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
}
