using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using ExcedeDictionaryImporter.Models;

namespace ExcedeDictionaryImporter.Data;

/// <summary>
/// Reads/writes the Excede dictionary catalog (dbo.Excede_Tables / dbo.Excede_Columns) in VVGBI_Integrations.
/// EnsureSchemaAsync provisions the tables, TVP types and merge procs idempotently from an embedded script,
/// so the import works against a fresh database. The Merge* methods bulk-upsert via table-valued parameters.
/// </summary>
public sealed class ExcedeDictionaryRepository
{
    private const string SchemaResourceSuffix = "ExcedeDictionarySchema.sql";

    private readonly string _connectionString;

    public ExcedeDictionaryRepository(string connectionString) => _connectionString = connectionString;

    private SqlConnection Open() => new SqlConnection(_connectionString);

    public async Task TestConnectionAsync()
    {
        await using var connection = Open();
        await connection.OpenAsync();
        await connection.ExecuteScalarAsync<int>("SELECT 1;");
    }

    public async Task EnsureSchemaAsync()
    {
        var script = LoadSchemaScript();
        // Split on batch separators (a line that is only GO) -- CREATE TYPE/PROC must each begin a batch.
        var batches = Regex.Split(script, @"(?im)^[\t ]*GO[\t ]*$")
            .Where(b => !string.IsNullOrWhiteSpace(b));

        await using var connection = Open();
        await connection.OpenAsync();
        foreach (var batch in batches)
        {
            await connection.ExecuteAsync(batch);
        }
    }

    public async Task<int> MergeTablesAsync(IReadOnlyList<ExcedeTable> tables)
    {
        var tvp = BuildTablesTable(tables);
        await using var connection = Open();
        return await connection.ExecuteAsync(
            "dbo.Excede_Tables_Merge",
            new { rows = tvp.AsTableValuedParameter("dbo.Excede_Tables_TVP") },
            commandType: CommandType.StoredProcedure);
    }

    public async Task<int> MergeColumnsAsync(IReadOnlyList<ExcedeColumn> columns)
    {
        var tvp = BuildColumnsTable(columns);
        await using var connection = Open();
        return await connection.ExecuteAsync(
            "dbo.Excede_Columns_Merge",
            new { rows = tvp.AsTableValuedParameter("dbo.Excede_Columns_TVP") },
            commandType: CommandType.StoredProcedure);
    }

    // TVP column order MUST match the CREATE TYPE definitions in ExcedeDictionarySchema.sql.
    private static DataTable BuildTablesTable(IReadOnlyList<ExcedeTable> tables)
    {
        var dt = new DataTable();
        dt.Columns.Add("TableName", typeof(string));
        dt.Columns.Add("Module", typeof(string));
        dt.Columns.Add("BusinessName", typeof(string));
        dt.Columns.Add("Description", typeof(string));
        dt.Columns.Add("Grain", typeof(string));
        dt.Columns.Add("PrimaryKeyText", typeof(string));

        foreach (var t in tables)
        {
            dt.Rows.Add(
                Cell(t.TableName, 128),
                Cell(t.Module, 60),
                Cell(t.BusinessName, 200),
                Cell(t.Description, 4000),
                Cell(t.Grain, 400),
                Cell(t.PrimaryKey, 400));
        }

        return dt;
    }

    private static DataTable BuildColumnsTable(IReadOnlyList<ExcedeColumn> columns)
    {
        var dt = new DataTable();
        dt.Columns.Add("TableName", typeof(string));
        dt.Columns.Add("ColumnName", typeof(string));
        dt.Columns.Add("Ordinal", typeof(int));
        dt.Columns.Add("BusinessName", typeof(string));
        dt.Columns.Add("Description", typeof(string));
        dt.Columns.Add("IsSensitive", typeof(bool));
        dt.Columns.Add("IsFlag", typeof(bool));
        dt.Columns.Add("IsTernary", typeof(bool));
        dt.Columns.Add("FlagDecode", typeof(string));

        foreach (var c in columns)
        {
            dt.Rows.Add(
                Cell(c.TableName, 128),
                Cell(c.ColumnName, 128),
                c.Ordinal,
                Cell(c.BusinessName, 200),
                Cell(c.Description, 4000),
                c.IsSensitive,
                c.IsFlag,
                c.IsTernary,
                Cell(c.FlagDecode, 500));
        }

        return dt;
    }

    private static object Cell(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DBNull.Value;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed.Substring(0, maxLength);
    }

    private static string LoadSchemaScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(SchemaResourceSuffix, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded schema script '{SchemaResourceSuffix}' not found.");

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
