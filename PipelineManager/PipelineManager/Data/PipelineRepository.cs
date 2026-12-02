using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using PipelineManager.Models;
using SchemaStudio.Data;

namespace PipelineManager.Data;

/// <summary>Dapper data access for the Fabric control tables: dbo._Pipeline_FSQL (pipelines),
/// dbo._ExcedeETLTable (table catalog -- one set of movement procs per table), and dbo._PipelineTable_FSQL
/// (membership -- a table's place + schedule in a pipeline).</summary>
public sealed class PipelineRepository
{
    private readonly string _connectionString;

    public PipelineRepository(string connectionString) => _connectionString = connectionString;

    private SqlConnection Open() => new SqlConnection(_connectionString);

    public async Task TestConnectionAsync()
    {
        await using var cn = Open();
        await cn.OpenAsync();
        await cn.ExecuteScalarAsync<int>("SELECT 1;");
    }

    /// <summary>
    /// Executes generated DDL/proc batches against the bronze connection, each as its own command (CREATE OR
    /// ALTER PROCEDURE must be the first statement in its batch). Operator-initiated via the Apply buttons.
    /// </summary>
    public async Task ExecuteBatchesAsync(IEnumerable<string> batches)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch))
            {
                continue;
            }

            await using var cmd = cn.CreateCommand();
            cmd.CommandText = batch;
            cmd.CommandTimeout = 180;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    // ---- Pipelines (dbo._Pipeline_FSQL) ----

    public async Task<List<Pipeline>> GetPipelinesFsqlAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<Pipeline>(
            "SELECT PipelineId, PipelineName, WorkspaceName, RunSeq, Enabled FROM dbo.[_Pipeline_FSQL] ORDER BY RunSeq, PipelineName;");
        return rows.ToList();
    }

    public async Task SavePipelineFsqlAsync(Pipeline pipeline)
    {
        await using var cn = Open();
        if (pipeline.PipelineId == 0)
        {
            pipeline.PipelineId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_Pipeline_FSQL] (PipelineName, WorkspaceName, RunSeq, Enabled)
                  OUTPUT INSERTED.PipelineId
                  VALUES (@PipelineName, @WorkspaceName, @RunSeq, @Enabled);", pipeline);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_Pipeline_FSQL]
                  SET PipelineName = @PipelineName, WorkspaceName = @WorkspaceName,
                      RunSeq = @RunSeq, Enabled = @Enabled
                  WHERE PipelineId = @PipelineId;", pipeline);
        }
    }

    public async Task DeletePipelineFsqlAsync(int pipelineId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_Pipeline_FSQL] WHERE PipelineId = @pipelineId;", new { pipelineId });
    }

    public async Task<int> GetTableCountForPipelineFsqlAsync(string pipelineName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int>(
            @"SELECT COUNT(*)
              FROM dbo.[_PipelineTable_FSQL] t
              JOIN dbo.[_Pipeline_FSQL] p ON p.PipelineId = t.PipelineId
              WHERE p.PipelineName = @pipelineName;", new { pipelineName });
    }

    // ---- FSQL tables (dbo._PipelineTable_FSQL) ----

    // A membership row joined to its pipeline and to the Excede ETL table catalog. The table identity + its one set
    // of movement proc/table names come from dbo._ExcedeETLTable; the membership carries only the per-pipeline schedule.
    public async Task<List<PipelineTableFsql>> GetTablesFsqlAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<PipelineTableFsql>(
            @"SELECT t.PipelineTableId, t.PipelineId, p.PipelineName, t.TableId, e.TableName AS BronzeTableName,
                     t.GroupSeq, t.Enabled, t.AllTime, t.FromDate,
                     e.Dms02LoadProc, e.Dms02GetChangesProc, e.SqlStagingTable, e.SqlBronzeTable,
                     e.SqlBronzeMergeProc, e.SqlSilverMergeProc, e.SqlSilverGetChangesProc,
                     e.GoldStagingTable, e.GoldTable, e.GoldMergeWHProc
              FROM dbo.[_PipelineTable_FSQL] t
              JOIN dbo.[_Pipeline_FSQL]   p ON p.PipelineId = t.PipelineId
              JOIN dbo.[_ExcedeETLTable]  e ON e.TableId    = t.TableId
              ORDER BY p.PipelineName, t.GroupSeq, e.TableName;");
        return rows.ToList();
    }

    // Persists a table's membership in a pipeline. Two steps: (1) upsert the table's catalog row (one per table name,
    // holding its single set of movement proc/table names), capturing TableId; (2) upsert the membership (one per
    // pipeline+table) with the per-pipeline schedule.
    public async Task SaveTableFsqlAsync(PipelineTableFsql table)
    {
        await using var cn = Open();

        // 1) Catalog row (get-or-create by name); refresh the proc names so a naming change propagates.
        var tableId = await cn.ExecuteScalarAsync<int?>(
            "SELECT TableId FROM dbo.[_ExcedeETLTable] WHERE TableName = @BronzeTableName;", table);
        if (tableId is int existingTableId)
        {
            table.TableId = existingTableId;
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_ExcedeETLTable]
                  SET Dms02LoadProc = @Dms02LoadProc, Dms02GetChangesProc = @Dms02GetChangesProc,
                      SqlStagingTable = @SqlStagingTable, SqlBronzeTable = @SqlBronzeTable,
                      SqlBronzeMergeProc = @SqlBronzeMergeProc, SqlSilverMergeProc = @SqlSilverMergeProc,
                      SqlSilverGetChangesProc = @SqlSilverGetChangesProc, GoldStagingTable = @GoldStagingTable,
                      GoldTable = @GoldTable, GoldMergeWHProc = @GoldMergeWHProc
                  WHERE TableId = @TableId;", table);
        }
        else
        {
            table.TableId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_ExcedeETLTable]
                      (TableName, Dms02LoadProc, Dms02GetChangesProc, SqlStagingTable, SqlBronzeTable, SqlBronzeMergeProc,
                       SqlSilverMergeProc, SqlSilverGetChangesProc, GoldStagingTable, GoldTable, GoldMergeWHProc)
                  OUTPUT INSERTED.TableId
                  VALUES (@BronzeTableName, @Dms02LoadProc, @Dms02GetChangesProc, @SqlStagingTable, @SqlBronzeTable, @SqlBronzeMergeProc,
                          @SqlSilverMergeProc, @SqlSilverGetChangesProc, @GoldStagingTable, @GoldTable, @GoldMergeWHProc);", table);
        }

        // 2) Membership (get-or-create by pipeline+table), schedule only.
        if (table.PipelineTableId == 0)
        {
            var existingId = await cn.ExecuteScalarAsync<int?>(
                "SELECT PipelineTableId FROM dbo.[_PipelineTable_FSQL] WHERE PipelineId = @PipelineId AND TableId = @TableId;",
                table);
            if (existingId is int found)
            {
                table.PipelineTableId = found;
            }
        }

        if (table.PipelineTableId == 0)
        {
            // Membership carries only the pipeline link + schedule; the table's proc/table names live on _ExcedeETLTable.
            table.PipelineTableId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_PipelineTable_FSQL]
                      (PipelineId, TableId, GroupSeq, Enabled, AllTime, FromDate)
                  OUTPUT INSERTED.PipelineTableId
                  VALUES (@PipelineId, @TableId, @GroupSeq, @Enabled, @AllTime, @FromDate);", table);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_PipelineTable_FSQL]
                  SET TableId = @TableId, GroupSeq = @GroupSeq, Enabled = @Enabled, AllTime = @AllTime, FromDate = @FromDate
                  WHERE PipelineTableId = @PipelineTableId;", table);
        }
    }

    public async Task DeleteTableFsqlAsync(int pipelineTableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_PipelineTable_FSQL] WHERE PipelineTableId = @pipelineTableId;", new { pipelineTableId });
    }

    /// <summary>Pipeline names that include the given table (via the catalog), for the "In pipelines" indicator.</summary>
    public async Task<List<string>> GetPipelinesForTableAsync(string tableName)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            @"SELECT p.PipelineName
              FROM dbo.[_PipelineTable_FSQL] t
              JOIN dbo.[_Pipeline_FSQL]  p ON p.PipelineId = t.PipelineId
              JOIN dbo.[_ExcedeETLTable] e ON e.TableId    = t.TableId
              WHERE e.TableName = @tableName
              ORDER BY p.PipelineName;", new { tableName });
        return rows.ToList();
    }

    // ---- Lakehouse pipelines (dbo._Pipeline_Lakehouse / dbo._PipelineTable_Lakehouse) ----
    // Parallel to the FSQL control tables, for the Fabric LAKEHOUSE target. Unlike FSQL (object names on the
    // _ExcedeETLTable catalog), the lakehouse membership row carries its own object names -- DMS02 extract procs plus
    // the staging/bronze/silver Delta tables and the Spark notebook; the medallion ends at silver (no gold). TableId
    // resolves the table name through the shared _ExcedeETLTable catalog.

    public async Task<List<Pipeline>> GetPipelinesLakehouseAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<Pipeline>(
            "SELECT PipelineId, PipelineName, WorkspaceName, RunSeq, Enabled FROM dbo.[_Pipeline_Lakehouse] ORDER BY RunSeq, PipelineName;");
        return rows.ToList();
    }

    public async Task SavePipelineLakehouseAsync(Pipeline pipeline)
    {
        await using var cn = Open();
        if (pipeline.PipelineId == 0)
        {
            pipeline.PipelineId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_Pipeline_Lakehouse] (PipelineName, WorkspaceName, RunSeq, Enabled)
                  OUTPUT INSERTED.PipelineId
                  VALUES (@PipelineName, @WorkspaceName, @RunSeq, @Enabled);", pipeline);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_Pipeline_Lakehouse]
                  SET PipelineName = @PipelineName, WorkspaceName = @WorkspaceName,
                      RunSeq = @RunSeq, Enabled = @Enabled
                  WHERE PipelineId = @PipelineId;", pipeline);
        }
    }

    public async Task DeletePipelineLakehouseAsync(int pipelineId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_Pipeline_Lakehouse] WHERE PipelineId = @pipelineId;", new { pipelineId });
    }

    public async Task<int> GetTableCountForPipelineLakehouseAsync(string pipelineName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int>(
            @"SELECT COUNT(*)
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_Pipeline_Lakehouse] p ON p.PipelineId = t.PipelineId
              WHERE p.PipelineName = @pipelineName;", new { pipelineName });
    }

    // A membership row joined to its pipeline and to the Excede ETL table catalog (for the table name). The lakehouse
    // object names live on the membership row itself.
    public async Task<List<PipelineTableLakehouse>> GetTablesLakehouseAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<PipelineTableLakehouse>(
            @"SELECT t.PipelineTableId, t.PipelineId, p.PipelineName, t.TableId, e.TableName AS BronzeTableName,
                     t.GroupSeq, t.Enabled, t.AllTime, t.FromDate,
                     t.Dms02LoadProc, t.Dms02GetChangesProc, t.LakehouseStagingTable, t.LakehouseBronzeTable,
                     t.LakehouseSilverTable, t.NotebookName, t.NotebookId
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_Pipeline_Lakehouse] p ON p.PipelineId = t.PipelineId
              JOIN dbo.[_ExcedeETLTable]     e ON e.TableId    = t.TableId
              ORDER BY p.PipelineName, t.GroupSeq, e.TableName;");
        return rows.ToList();
    }

    // Persists a table's membership in a lakehouse pipeline. Resolves/creates the shared catalog row for the name (to
    // get TableId -- the lakehouse object names themselves are stored on the membership row), then upserts the membership.
    public async Task SaveTableLakehouseAsync(PipelineTableLakehouse table)
    {
        table.TableId = await EnsureExcedeTableIdAsync(table.BronzeTableName);

        await using var cn = Open();
        if (table.PipelineTableId == 0)
        {
            var existingId = await cn.ExecuteScalarAsync<int?>(
                "SELECT PipelineTableId FROM dbo.[_PipelineTable_Lakehouse] WHERE PipelineId = @PipelineId AND TableId = @TableId;",
                table);
            if (existingId is int found)
            {
                table.PipelineTableId = found;
            }
        }

        if (table.PipelineTableId == 0)
        {
            table.PipelineTableId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_PipelineTable_Lakehouse]
                      (PipelineId, TableId, GroupSeq, Enabled, AllTime, FromDate,
                       Dms02LoadProc, Dms02GetChangesProc, LakehouseStagingTable, LakehouseBronzeTable,
                       LakehouseSilverTable, NotebookName, NotebookId)
                  OUTPUT INSERTED.PipelineTableId
                  VALUES (@PipelineId, @TableId, @GroupSeq, @Enabled, @AllTime, @FromDate,
                          @Dms02LoadProc, @Dms02GetChangesProc, @LakehouseStagingTable, @LakehouseBronzeTable,
                          @LakehouseSilverTable, @NotebookName, @NotebookId);", table);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_PipelineTable_Lakehouse]
                  SET TableId = @TableId, GroupSeq = @GroupSeq, Enabled = @Enabled, AllTime = @AllTime, FromDate = @FromDate,
                      Dms02LoadProc = @Dms02LoadProc, Dms02GetChangesProc = @Dms02GetChangesProc,
                      LakehouseStagingTable = @LakehouseStagingTable, LakehouseBronzeTable = @LakehouseBronzeTable,
                      LakehouseSilverTable = @LakehouseSilverTable, NotebookName = @NotebookName, NotebookId = @NotebookId
                  WHERE PipelineTableId = @PipelineTableId;", table);
        }
    }

    public async Task DeleteTableLakehouseAsync(int pipelineTableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_PipelineTable_Lakehouse] WHERE PipelineTableId = @pipelineTableId;", new { pipelineTableId });
    }

    /// <summary>Lakehouse pipeline names that include the given table (via the catalog), for the "In pipelines" indicator.</summary>
    public async Task<List<string>> GetPipelinesForTableLakehouseAsync(string tableName)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            @"SELECT p.PipelineName
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_Pipeline_Lakehouse] p ON p.PipelineId = t.PipelineId
              JOIN dbo.[_ExcedeETLTable]     e ON e.TableId    = t.TableId
              WHERE e.TableName = @tableName
              ORDER BY p.PipelineName;", new { tableName });
        return rows.ToList();
    }

    // ---- Column selection catalog (dbo._ExcedeETLColumn) ----

    /// <summary>The catalog TableId for a table name, or 0 if it has no catalog row yet.</summary>
    public async Task<int> GetExcedeTableIdAsync(string tableName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int?>(
            "SELECT TableId FROM dbo.[_ExcedeETLTable] WHERE TableName = @tableName;", new { tableName }) ?? 0;
    }

    /// <summary>Gets the catalog TableId for a table, creating the catalog row (proc names from ProcNaming) if absent.</summary>
    public async Task<int> EnsureExcedeTableIdAsync(string tableName)
    {
        await using var cn = Open();
        var existing = await cn.ExecuteScalarAsync<int?>(
            "SELECT TableId FROM dbo.[_ExcedeETLTable] WHERE TableName = @tableName;", new { tableName });
        if (existing is int id)
        {
            return id;
        }

        var p = new
        {
            TableName = tableName,
            Dms02LoadProc = Services.ProcNaming.LoadProc(tableName),
            Dms02GetChangesProc = Services.ProcNaming.GetChangesProc(tableName),
            SqlStagingTable = Services.ProcNaming.FabricStagingTable(tableName),
            SqlBronzeTable = Services.ProcNaming.FabricBronzeTable(tableName),
            SqlBronzeMergeProc = Services.ProcNaming.FabricMergeProc(tableName),
            SqlSilverMergeProc = Services.ProcNaming.SilverMergeProc(tableName),
            SqlSilverGetChangesProc = Services.ProcNaming.SilverGetChangesProc(tableName),
            GoldStagingTable = Services.ProcNaming.GoldStagingTable(tableName),
            GoldTable = Services.ProcNaming.GoldTable(tableName),
            GoldMergeWHProc = Services.ProcNaming.GoldMergeWHProc(tableName)
        };
        return await cn.ExecuteScalarAsync<int>(
            @"INSERT INTO dbo.[_ExcedeETLTable]
                  (TableName, Dms02LoadProc, Dms02GetChangesProc, SqlStagingTable, SqlBronzeTable, SqlBronzeMergeProc,
                   SqlSilverMergeProc, SqlSilverGetChangesProc, GoldStagingTable, GoldTable, GoldMergeWHProc)
              OUTPUT INSERTED.TableId
              VALUES (@TableName, @Dms02LoadProc, @Dms02GetChangesProc, @SqlStagingTable, @SqlBronzeTable, @SqlBronzeMergeProc,
                      @SqlSilverMergeProc, @SqlSilverGetChangesProc, @GoldStagingTable, @GoldTable, @GoldMergeWHProc);", p);
    }

    /// <summary>Saved column inclusion choices for a catalog table (empty when tableId is 0 or none stored yet).</summary>
    public async Task<List<ExcedeColumnChoice>> GetColumnChoicesAsync(int tableId)
    {
        if (tableId == 0)
        {
            return new List<ExcedeColumnChoice>();
        }

        await using var cn = Open();
        var rows = await cn.QueryAsync<ExcedeColumnChoice>(
            @"SELECT ColumnName, Included, ExcludeNote, Ordinal
              FROM dbo.[_ExcedeETLColumn] WHERE TableId = @tableId;", new { tableId });
        return rows.ToList();
    }

    /// <summary>Upserts the column inclusion choices for a catalog table (one row per column, keyed TableId + ColumnName).</summary>
    public async Task SaveColumnChoicesAsync(int tableId, IEnumerable<ExcedeColumnChoice> choices)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var c in choices)
        {
            await cn.ExecuteAsync(
                @"MERGE dbo.[_ExcedeETLColumn] AS tgt
                  USING (SELECT @tableId AS TableId, @ColumnName AS ColumnName) AS src
                     ON tgt.TableId = src.TableId AND tgt.ColumnName = src.ColumnName
                  WHEN MATCHED THEN
                      UPDATE SET Included = @Included, ExcludeNote = @ExcludeNote, SourceType = @SqlType, Ordinal = @Ordinal
                  WHEN NOT MATCHED THEN
                      INSERT (TableId, ColumnName, Included, ExcludeNote, SourceType, Ordinal)
                      VALUES (@tableId, @ColumnName, @Included, @ExcludeNote, @SqlType, @Ordinal);",
                new { tableId, c.ColumnName, c.Included, c.ExcludeNote, c.SqlType, c.Ordinal });
        }
    }

    /// <summary>User tables in the bronze DB dbo, excluding our underscore-prefixed control tables.</summary>
    public async Task<List<string>> GetBronzeTableNamesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name NOT LIKE '[_]%' ORDER BY name;");
        return rows.ToList();
    }

    /// <summary>
    /// User tables in the Excede source database dbo, reached by three-part name over the same connection
    /// (ExcedeSchema is on the same server as bronze). Used to pick which Excede tables to bring into bronze.
    /// </summary>
    public async Task<List<string>> GetExcedeTableNamesAsync(string database)
    {
        await using var cn = Open();
        var sql = $@"SELECT TABLE_NAME
                     FROM {QuoteDatabase(database)}.INFORMATION_SCHEMA.TABLES
                     WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA = 'dbo'
                     ORDER BY TABLE_NAME;";
        var rows = await cn.QueryAsync<string>(sql);
        return rows.ToList();
    }

    /// <summary>Bracket-quotes a database identifier for safe use in a three-part name.</summary>
    private static string QuoteDatabase(string database) => "[" + database.Replace("]", "]]") + "]";

    /// <summary>
    /// Excede source table columns (name + base SQL type + nullability) in ordinal order, reached by three-part
    /// name. UDT aliases (t_text50, t_int, timestamp, ...) resolve to base types so the bronze CREATE TABLE never
    /// depends on the source UDTs; native types keep their declared length/precision.
    /// </summary>
    public async Task<List<BronzeColumn>> GetExcedeColumnsAsync(string database, string table)
    {
        await using var cn = Open();
        var sql = $@"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, DATETIME_PRECISION, IS_NULLABLE
                     FROM {QuoteDatabase(database)}.INFORMATION_SCHEMA.COLUMNS
                     WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = @table
                     ORDER BY ORDINAL_POSITION;";
        var rows = await cn.QueryAsync<ColumnRow>(sql, new { table });
        return rows.Select(r => new BronzeColumn(
                r.COLUMN_NAME,
                ResolveExcedeType(r),
                string.Equals(r.IS_NULLABLE, "YES", System.StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>Excede source primary-key column names in key order (empty if the table has no PK).</summary>
    public async Task<List<string>> GetExcedePrimaryKeyColumnsAsync(string database, string table)
    {
        await using var cn = Open();
        var db = QuoteDatabase(database);
        var sql = $@"SELECT kcu.COLUMN_NAME
                     FROM {db}.INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                     JOIN {db}.INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
                       ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
                      AND tc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
                     WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY'
                       AND tc.TABLE_SCHEMA = 'dbo' AND tc.TABLE_NAME = @table
                     ORDER BY kcu.ORDINAL_POSITION;";
        var rows = await cn.QueryAsync<string>(sql, new { table });
        return rows.ToList();
    }

    /// <summary>
    /// Declared foreign keys on an Excede source table, read from sys.foreign_keys over a three-part name (the same
    /// introspection path as columns/PKs -- no SMO). Each FK pairs this table's local column(s) with the referenced
    /// table's column(s) in key order. Excede declares few real FK constraints, so this is usually sparse -- the
    /// curated relationships in the Schema Studio store fill the rest.
    /// </summary>
    public async Task<List<SilverForeignKey>> GetExcedeForeignKeysAsync(string database, string table)
    {
        await using var cn = Open();
        var db = QuoteDatabase(database);
        var sql = $@"SELECT fk.name            AS ForeignKeyName,
                            rt.name            AS ReferencedTable,
                            pc.name            AS LocalColumn,
                            rc.name            AS ReferencedColumn,
                            fkc.constraint_column_id AS Ordinal
                     FROM {db}.sys.foreign_keys fk
                     JOIN {db}.sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
                     JOIN {db}.sys.tables   pt ON pt.object_id = fk.parent_object_id
                     JOIN {db}.sys.schemas  ps ON ps.schema_id = pt.schema_id
                     JOIN {db}.sys.columns  pc ON pc.object_id = fk.parent_object_id AND pc.column_id = fkc.parent_column_id
                     JOIN {db}.sys.tables   rt ON rt.object_id = fk.referenced_object_id
                     JOIN {db}.sys.columns  rc ON rc.object_id = fk.referenced_object_id AND rc.column_id = fkc.referenced_column_id
                     WHERE ps.name = 'dbo' AND pt.name = @table
                     ORDER BY fk.name, fkc.constraint_column_id;";
        var rows = await cn.QueryAsync<ForeignKeyRow>(sql, new { table });
        return rows
            .GroupBy(r => r.ForeignKeyName)
            .Select(g => new SilverForeignKey(
                g.First().ReferencedTable,
                g.OrderBy(r => r.Ordinal)
                    .Select(r => (r.LocalColumn, r.ReferencedColumn))
                    .ToList()))
            .ToList();
    }

    // Resolve an Excede source column's declared type to a concrete base type for the bronze table. A UDT alias
    // resolves by name and carries its own length (t_text50 -> varchar(50)); a native type keeps its declared
    // length/precision.
    private static string ResolveExcedeType(ColumnRow r)
    {
        var resolved = UdtTypeResolver.ResolveByName(r.DATA_TYPE);
        return string.Equals(resolved, r.DATA_TYPE, System.StringComparison.OrdinalIgnoreCase)
            ? FormatNativeType(r)
            : resolved;
    }

    private static string FormatNativeType(ColumnRow r)
    {
        var type = r.DATA_TYPE.ToLowerInvariant();
        switch (type)
        {
            case "varchar":
            case "char":
            case "nvarchar":
            case "nchar":
            case "binary":
            case "varbinary":
                var length = r.CHARACTER_MAXIMUM_LENGTH is null or -1
                    ? "max"
                    : r.CHARACTER_MAXIMUM_LENGTH.Value.ToString();
                return $"{type}({length})";
            case "decimal":
            case "numeric":
                return $"{type}({r.NUMERIC_PRECISION ?? 18}, {r.NUMERIC_SCALE ?? 0})";
            default:
                return type;
        }
    }

    /// <summary>Bronze dbo table columns (name + Fabric-warehouse-mapped type + nullability) in ordinal order.</summary>
    public async Task<List<BronzeColumn>> GetBronzeColumnsAsync(string table)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<ColumnRow>(
            @"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, DATETIME_PRECISION, IS_NULLABLE
              FROM INFORMATION_SCHEMA.COLUMNS
              WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = @table
              ORDER BY ORDINAL_POSITION;", new { table });

        return rows.Select(r => new BronzeColumn(
                r.COLUMN_NAME,
                ConformedMetadataType(r.COLUMN_NAME)
                    ?? Services.BronzeCodeGen.MapFabricType(r.DATA_TYPE, r.CHARACTER_MAXIMUM_LENGTH, r.NUMERIC_PRECISION, r.NUMERIC_SCALE, r.DATETIME_PRECISION),
                string.Equals(r.IS_NULLABLE, "YES", System.StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    // Conformed metadata columns the bronze load adds are known ASCII (a database name, a table name), so pin them
    // to a tight fixed width instead of letting the UTF-8 byte multiplier inflate them -- they never hold a
    // multi-byte char. Returns null for everything else so normal type mapping applies.
    private static string? ConformedMetadataType(string columnName) =>
        string.Equals(columnName, "SourceDB", System.StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnName, "TableName", System.StringComparison.OrdinalIgnoreCase)
            ? "varchar(128)"
            : null;

    /// <summary>Bronze dbo table primary-key column names, in key order (empty if the table has no PK).</summary>
    public async Task<List<string>> GetBronzePrimaryKeyColumnsAsync(string table)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            @"SELECT kcu.COLUMN_NAME
              FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
              JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
                ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
               AND tc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
              WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY'
                AND tc.TABLE_SCHEMA = 'dbo' AND tc.TABLE_NAME = @table
              ORDER BY kcu.ORDINAL_POSITION;", new { table });
        return rows.ToList();
    }

    private sealed class ColumnRow
    {
        public string COLUMN_NAME { get; set; } = "";
        public string DATA_TYPE { get; set; } = "";
        public int? CHARACTER_MAXIMUM_LENGTH { get; set; }
        public byte? NUMERIC_PRECISION { get; set; }
        public int? NUMERIC_SCALE { get; set; }
        public short? DATETIME_PRECISION { get; set; }
        public string IS_NULLABLE { get; set; } = "";
    }

    private sealed class ForeignKeyRow
    {
        public string ForeignKeyName { get; set; } = "";
        public string ReferencedTable { get; set; } = "";
        public string LocalColumn { get; set; } = "";
        public string ReferencedColumn { get; set; } = "";
        public int Ordinal { get; set; }
    }

    /// <summary>Returns the object names that do NOT exist in the database (via OBJECT_ID).</summary>
    public async Task<List<string>> GetMissingObjectsAsync(IEnumerable<string> names)
    {
        var missing = new List<string>();
        await using var cn = Open();
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())
        {
            var id = await cn.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@name);", new { name });
            if (id is null)
            {
                missing.Add(name);
            }
        }

        return missing;
    }

    /// <summary>The exact deployed text of a MODULE (stored procedure, view, function) via OBJECT_DEFINITION -- its
    /// comments included verbatim. Null when the name isn't a module (e.g. a table) or doesn't exist.</summary>
    public async Task<string?> GetModuleDefinitionAsync(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return null;
        }

        await using var cn = Open();
        await cn.OpenAsync();
        return await cn.ExecuteScalarAsync<string?>(
            "SELECT OBJECT_DEFINITION(OBJECT_ID(@objectName));", new { objectName });
    }

    /// <summary>The deployed columns of a table (name + a "type NULL/NOT NULL" spec) in ordinal order, from the catalog.
    /// Empty when the name isn't a visible table. The caller renders these into the proposed script's own layout so the
    /// diff compares apples-to-apples (SQL Server keeps no original CREATE TABLE text or comments for a table).</summary>
    public async Task<List<DeployedColumn>> GetDeployedTableColumnsAsync(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return new List<DeployedColumn>();
        }

        var (schema, name) = SplitObjectName(objectName);
        await using var cn = Open();
        await cn.OpenAsync();
        var columns = await cn.QueryAsync<CatalogColumn>(
            @"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, IS_NULLABLE
              FROM INFORMATION_SCHEMA.COLUMNS
              WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @name
              ORDER BY ORDINAL_POSITION;", new { schema, name });
        return columns.Select(c =>
        {
            var nullSpec = string.Equals(c.IS_NULLABLE, "NO", System.StringComparison.OrdinalIgnoreCase) ? "NOT NULL" : "NULL";
            return new DeployedColumn(c.COLUMN_NAME, $"{FormatCatalogType(c)} {nullSpec}");
        }).ToList();
    }

    // Splits "schema.name" (bracketed or not) into parts; defaults the schema to dbo when none is given.
    private static (string Schema, string Name) SplitObjectName(string objectName)
    {
        var parts = objectName.Replace("[", "").Replace("]", "").Split('.');
        return parts.Length >= 2 ? (parts[^2], parts[^1]) : ("dbo", parts[^1]);
    }

    private static string FormatCatalogType(CatalogColumn c)
    {
        var t = c.DATA_TYPE.ToLowerInvariant();
        switch (t)
        {
            case "varchar":
            case "char":
            case "nvarchar":
            case "nchar":
            case "varbinary":
            case "binary":
                var len = c.CHARACTER_MAXIMUM_LENGTH == -1 ? "max" : (c.CHARACTER_MAXIMUM_LENGTH?.ToString() ?? "1");
                return $"{t}({len})";
            case "decimal":
            case "numeric":
                return $"{t}({c.NUMERIC_PRECISION},{c.NUMERIC_SCALE})";
            default:
                return t;
        }
    }

    // Row shape for the INFORMATION_SCHEMA.COLUMNS reconstruction query (Dapper maps by column name).
    private sealed class CatalogColumn
    {
        public string COLUMN_NAME { get; set; } = "";
        public string DATA_TYPE { get; set; } = "";
        public int? CHARACTER_MAXIMUM_LENGTH { get; set; }
        public byte? NUMERIC_PRECISION { get; set; }
        public int? NUMERIC_SCALE { get; set; }
        public string IS_NULLABLE { get; set; } = "YES";
    }
}
