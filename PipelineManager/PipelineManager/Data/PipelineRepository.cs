using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using PipelineManager.Models;

namespace PipelineManager.Data;

/// <summary>Dapper data access for the pipeline control tables (dbo._Pipeline / dbo._PipelineTable).</summary>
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

    // ---- Pipelines ----

    public async Task<List<Pipeline>> GetPipelinesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<Pipeline>(
            "SELECT PipelineId, PipelineName, WorkspaceName, RunSeq, Enabled FROM dbo.[_Pipeline] ORDER BY RunSeq, PipelineName;");
        return rows.ToList();
    }

    public async Task SavePipelineAsync(Pipeline pipeline)
    {
        await using var cn = Open();
        if (pipeline.PipelineId == 0)
        {
            pipeline.PipelineId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_Pipeline] (PipelineName, WorkspaceName, RunSeq, Enabled)
                  OUTPUT INSERTED.PipelineId
                  VALUES (@PipelineName, @WorkspaceName, @RunSeq, @Enabled);", pipeline);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_Pipeline]
                  SET PipelineName = @PipelineName, WorkspaceName = @WorkspaceName,
                      RunSeq = @RunSeq, Enabled = @Enabled
                  WHERE PipelineId = @PipelineId;", pipeline);
        }
    }

    public async Task DeletePipelineAsync(int pipelineId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_Pipeline] WHERE PipelineId = @pipelineId;", new { pipelineId });
    }

    /// <summary>How many tables reference a pipeline -- used to warn before deleting it.</summary>
    public async Task<int> GetTableCountForPipelineAsync(string pipelineName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.[_PipelineTable] WHERE PipelineName = @pipelineName;", new { pipelineName });
    }

    // ---- Tables ----

    public async Task<List<PipelineTable>> GetTablesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<PipelineTable>(
            @"SELECT PipelineTableId, PipelineName, BronzeTableName, GroupSeq, Enabled, AllTime, FromDate,
                     LoadProc, GetChangesProc, WarehouseTable, WarehouseMergeProc
              FROM dbo.[_PipelineTable]
              ORDER BY PipelineName, GroupSeq, BronzeTableName;");
        return rows.ToList();
    }

    public async Task SaveTableAsync(PipelineTable table)
    {
        await using var cn = Open();

        // Idempotency guard: a new row (no Id) whose natural key (PipelineName + BronzeTableName)
        // already exists adopts that Id and UPDATEs in place, so re-saving never inserts a duplicate.
        if (table.PipelineTableId == 0)
        {
            var existingId = await cn.ExecuteScalarAsync<int?>(
                "SELECT PipelineTableId FROM dbo.[_PipelineTable] WHERE PipelineName = @PipelineName AND BronzeTableName = @BronzeTableName;",
                table);
            if (existingId is int found)
            {
                table.PipelineTableId = found;
            }
        }

        if (table.PipelineTableId == 0)
        {
            table.PipelineTableId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_PipelineTable]
                      (PipelineName, BronzeTableName, GroupSeq, Enabled, AllTime, FromDate,
                       LoadProc, GetChangesProc, WarehouseTable, WarehouseMergeProc)
                  OUTPUT INSERTED.PipelineTableId
                  VALUES (@PipelineName, @BronzeTableName, @GroupSeq, @Enabled, @AllTime, @FromDate,
                          @LoadProc, @GetChangesProc, @WarehouseTable, @WarehouseMergeProc);", table);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_PipelineTable]
                  SET PipelineName = @PipelineName, BronzeTableName = @BronzeTableName, GroupSeq = @GroupSeq,
                      Enabled = @Enabled, AllTime = @AllTime, FromDate = @FromDate,
                      LoadProc = @LoadProc, GetChangesProc = @GetChangesProc,
                      WarehouseTable = @WarehouseTable,
                      WarehouseMergeProc = @WarehouseMergeProc
                  WHERE PipelineTableId = @PipelineTableId;", table);
        }
    }

    public async Task DeleteTableAsync(int pipelineTableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_PipelineTable] WHERE PipelineTableId = @pipelineTableId;", new { pipelineTableId });
    }

    /// <summary>User tables in the bronze DB dbo, excluding our underscore-prefixed control tables.</summary>
    public async Task<List<string>> GetBronzeTableNamesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name NOT LIKE '[_]%' ORDER BY name;");
        return rows.ToList();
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
                    ?? Services.WarehouseCodeGen.MapFabricType(r.DATA_TYPE, r.CHARACTER_MAXIMUM_LENGTH, r.NUMERIC_PRECISION, r.NUMERIC_SCALE, r.DATETIME_PRECISION),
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
}
