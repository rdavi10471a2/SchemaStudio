using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace PipelineManager.Data;

/// <summary>
/// Executes generated warehouse DDL/proc batches against the Fabric Warehouse (Bronze_WarehouseConnection).
/// Each batch is run as its own command -- the generator keeps CREATE SCHEMA / CREATE PROCEDURE in separate
/// batches, so no GO parsing is needed and Entra auth flows through the connection string.
/// </summary>
public sealed class WarehouseRepository
{
    private readonly string _connectionString;

    public WarehouseRepository(string connectionString) => _connectionString = connectionString;

    public async Task ApplyAsync(IEnumerable<string> batches)
    {
        await using var cn = new SqlConnection(_connectionString);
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
}
