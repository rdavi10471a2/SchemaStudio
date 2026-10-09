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
            @"SELECT PipelineTableId, PipelineName, SilverTableName, GroupSeq, Enabled, AllTime, FromDate,
                     MergeProc, GetProc, SilverSqlStagingTable, SilverSqlDboTable, SilverSqlProc
              FROM dbo.[_PipelineTable]
              ORDER BY PipelineName, GroupSeq, SilverTableName;");
        return rows.ToList();
    }

    public async Task SaveTableAsync(PipelineTable table)
    {
        await using var cn = Open();

        // Idempotency guard: a new row (no Id) whose natural key (PipelineName + SilverTableName)
        // already exists adopts that Id and UPDATEs in place, so re-saving never inserts a duplicate.
        if (table.PipelineTableId == 0)
        {
            var existingId = await cn.ExecuteScalarAsync<int?>(
                "SELECT PipelineTableId FROM dbo.[_PipelineTable] WHERE PipelineName = @PipelineName AND SilverTableName = @SilverTableName;",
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
                      (PipelineName, SilverTableName, GroupSeq, Enabled, AllTime, FromDate,
                       MergeProc, GetProc, SilverSqlStagingTable, SilverSqlDboTable, SilverSqlProc)
                  OUTPUT INSERTED.PipelineTableId
                  VALUES (@PipelineName, @SilverTableName, @GroupSeq, @Enabled, @AllTime, @FromDate,
                          @MergeProc, @GetProc, @SilverSqlStagingTable, @SilverSqlDboTable, @SilverSqlProc);", table);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_PipelineTable]
                  SET PipelineName = @PipelineName, SilverTableName = @SilverTableName, GroupSeq = @GroupSeq,
                      Enabled = @Enabled, AllTime = @AllTime, FromDate = @FromDate,
                      MergeProc = @MergeProc, GetProc = @GetProc,
                      SilverSqlStagingTable = @SilverSqlStagingTable, SilverSqlDboTable = @SilverSqlDboTable,
                      SilverSqlProc = @SilverSqlProc
                  WHERE PipelineTableId = @PipelineTableId;", table);
        }
    }

    public async Task DeleteTableAsync(int pipelineTableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_PipelineTable] WHERE PipelineTableId = @pipelineTableId;", new { pipelineTableId });
    }

    /// <summary>User tables in VVG_Silver.dbo, excluding our underscore-prefixed control tables.</summary>
    public async Task<List<string>> GetSilverTableNamesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name NOT LIKE '[_]%' ORDER BY name;");
        return rows.ToList();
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
