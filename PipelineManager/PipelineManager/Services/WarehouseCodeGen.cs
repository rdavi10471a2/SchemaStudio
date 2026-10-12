using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using PipelineManager.Models;

namespace PipelineManager.Services;

/// <summary>
/// One generated warehouse object, shown on its own review tab: a title plus the SQL batch(es) it needs. The
/// guard checks live with the block that needs them -- the table tab carries its PK, the proc tab carries the
/// schema guard -- so each tab is independently reviewable and can be applied on its own.
/// </summary>
public sealed record WarehouseArtifact(string Title, IReadOnlyList<string> Batches);

/// <summary>The generated warehouse objects for one bronze table.</summary>
public sealed record WarehouseScript(IReadOnlyList<WarehouseArtifact> Artifacts);

/// <summary>
/// Generates the Fabric Warehouse objects for a bronze table from its introspected schema:
///  - dbo.&lt;t&gt;          : the target, created only if absent; PK added NONCLUSTERED ... NOT ENFORCED via ALTER
///  - staging.&lt;t&gt;_Merge : MERGEs the lakehouse landing table ([Bronze_Source_System_Lakehouse].dbo.&lt;t&gt;)
///                        into dbo.&lt;t&gt; on the bronze PK with a SourceTS freshness guard (cross-database read)
/// The pipeline lands each run's rows in the lakehouse (gateway Copy) and the warehouse reads them cross-DB, so
/// there is no warehouse staging table. Fabric-warehouse dialect: no IDENTITY, PK NOT ENFORCED, no lock hints.
/// </summary>
public static class WarehouseCodeGen
{
    private const string StagingSchema = "staging";
    private const string DboSchema = "dbo";
    private const string SourceTsColumn = "SourceTS";

    // The lakehouse (same workspace) the pipeline Copy lands each run's rows in; the merge reads it cross-database.
    private const string LakehouseName = "Bronze_Source_System_Lakehouse";

    public static WarehouseScript Build(string table, IReadOnlyList<BronzeColumn> columns, IReadOnlyList<string> pkColumns)
    {
        var token = ProcNaming.SanitizeToken(table);
        var source = $"[{LakehouseName}].[{DboSchema}].[{token}]";
        var dbo = $"[{DboSchema}].[{token}]";

        // --- Tab 1: the dbo target table (created only if absent) plus its PK. Fabric only accepts a PK as a
        //     separate NONCLUSTERED NOT ENFORCED constraint, so the PK guard stays with the table it belongs to.
        var tableBatches = new List<string>
        {
            $"IF OBJECT_ID('{dbo}') IS NULL\n" + BuildCreateTable(dbo, columns, indent: "    ")
        };
        if (pkColumns.Count > 0)
        {
            var keys = string.Join(", ", pkColumns.Select(k => $"[{k}]"));
            tableBatches.Add(
                $"IF OBJECT_ID('{dbo}') IS NOT NULL\n" +
                $"   AND NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE [type] = 'PK' AND parent_object_id = OBJECT_ID('{dbo}'))\n" +
                $"    ALTER TABLE {dbo} ADD CONSTRAINT [PK_{token}] PRIMARY KEY NONCLUSTERED ({keys}) NOT ENFORCED;");
        }

        // --- Tab 2: the merge proc. It lives in the staging schema, so the schema-existence guard stays with it
        //     (the merge proc is the only thing that still needs that schema -- the landing table is in the lakehouse).
        var procBatches = new List<string>
        {
            $"IF SCHEMA_ID('{StagingSchema}') IS NULL EXEC('CREATE SCHEMA {StagingSchema};');",
            BuildMergeProc(token, dbo, source, columns, pkColumns)
        };

        return new WarehouseScript(new List<WarehouseArtifact>
        {
            new($"Warehouse table: {DboSchema}.{token}", tableBatches),
            new($"Warehouse merge proc: {StagingSchema}.{token}_Merge", procBatches)
        });
    }

    /// <summary>Maps a source INFORMATION_SCHEMA type to a Fabric-Warehouse-supported type.</summary>
    public static string MapFabricType(string dataType, int? charLen, byte? numPrecision, int? numScale, short? datePrecision)
    {
        var t = (dataType ?? "").ToLowerInvariant();
        string Len() => charLen is null or -1 ? "max" : charLen.Value.ToString(CultureInfo.InvariantCulture);
        // Fabric Warehouse varchar/char is UTF-8 BYTE length, so a source string column must be sized for the
        // bytes its data takes once round-tripped through the UTF-8 lakehouse/warehouse. Legacy code-page varchar
        // (Excede is SQL_Latin1_General_CP1 = cp1252: ASCII = 1 byte, accented Latin = 2) tops out ~2 bytes/char
        // in real data, so x2. Unicode nvarchar can reach supplementary-plane chars at 4 bytes, so x4. (varchar
        // past 8000 -> varchar(max); char caps at 8000.)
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

    private static string BuildCreateTable(string qualifiedName, IReadOnlyList<BronzeColumn> columns, string indent = "")
    {
        var sb = new StringBuilder();
        sb.Append($"{indent}CREATE TABLE {qualifiedName}\n{indent}(\n");
        for (var i = 0; i < columns.Count; i++)
        {
            var c = columns[i];
            var prefix = i == 0 ? "      " : "    , ";
            sb.Append($"{indent}{prefix}[{c.Name}] {c.SqlType} {(c.IsNullable ? "NULL" : "NOT NULL")}\n");
        }

        sb.Append($"{indent});");
        return sb.ToString();
    }

    private static string BuildMergeProc(
        string token,
        string dbo,
        string source,
        IReadOnlyList<BronzeColumn> columns,
        IReadOnlyList<string> pkColumns)
    {
        var sb = new StringBuilder();
        sb.Append($"CREATE OR ALTER PROCEDURE [{StagingSchema}].[{token}_Merge]\nAS\nBEGIN\n    SET NOCOUNT ON;\n\n");

        if (pkColumns.Count == 0)
        {
            sb.Append("    -- No primary key found on the bronze table, so a keyed MERGE cannot be generated.\n");
            sb.Append("    -- Add/restore the bronze PK, then regenerate.\n    RETURN;\nEND;");
            return sb.ToString();
        }

        var pkSet = new HashSet<string>(pkColumns, StringComparer.OrdinalIgnoreCase);
        var hasSourceTs = columns.Any(c => string.Equals(c.Name, SourceTsColumn, StringComparison.OrdinalIgnoreCase));
        var updateCols = columns.Where(c => !pkSet.Contains(c.Name)).Select(c => c.Name).ToList();

        // Explain what this proc does, right where it runs, so a reviewer (or future us) needs no outside context.
        sb.Append($"    -- Upsert this run's rows from the lakehouse landing table into the warehouse table.\n");
        sb.Append($"    --   source : {source}\n");
        sb.Append($"    --            (written by the pipeline Copy from on-prem bronze dbo.{token})\n");
        sb.Append($"    --   target : {dbo}\n");
        sb.Append($"    -- Matched on the bronze primary key ({string.Join(", ", pkColumns)}).\n");
        sb.Append(hasSourceTs
            ? $"    -- A matched row is updated only when src.[{SourceTsColumn}] (the source rowversion) is newer than\n" +
              $"    -- the target's, so re-running with equal/older data is a no-op. Rows with no match are inserted.\n"
            : "    -- A matched row is updated unconditionally (no SourceTS column present). Rows with no match are inserted.\n");
        sb.Append("    -- Deletes are intentionally not propagated here.\n\n");

        sb.Append($"    MERGE {dbo} AS tgt\n    USING {source} AS src\n");
        for (var i = 0; i < pkColumns.Count; i++)
        {
            sb.Append(i == 0
                ? $"        ON  tgt.[{pkColumns[i]}] = src.[{pkColumns[i]}]\n"
                : $"        AND tgt.[{pkColumns[i]}] = src.[{pkColumns[i]}]\n");
        }

        if (updateCols.Count > 0)
        {
            sb.Append(hasSourceTs
                ? $"    WHEN MATCHED AND src.[{SourceTsColumn}] > tgt.[{SourceTsColumn}] THEN\n"
                : "    WHEN MATCHED THEN\n");
            sb.Append("        UPDATE SET\n");
            for (var i = 0; i < updateCols.Count; i++)
            {
                sb.Append(i == 0
                    ? $"              tgt.[{updateCols[i]}] = src.[{updateCols[i]}]\n"
                    : $"            , tgt.[{updateCols[i]}] = src.[{updateCols[i]}]\n");
            }
        }

        sb.Append("    WHEN NOT MATCHED THEN\n        INSERT\n        (\n");
        for (var i = 0; i < columns.Count; i++)
        {
            sb.Append(i == 0 ? $"              [{columns[i].Name}]\n" : $"            , [{columns[i].Name}]\n");
        }

        sb.Append("        )\n        VALUES\n        (\n");
        for (var i = 0; i < columns.Count; i++)
        {
            sb.Append(i == 0 ? $"              src.[{columns[i].Name}]\n" : $"            , src.[{columns[i].Name}]\n");
        }

        sb.Append("        );\nEND;");
        return sb.ToString();
    }
}
