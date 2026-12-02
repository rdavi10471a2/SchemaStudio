using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SchemaStudio.Data.Repositories;

/// <summary>
/// Reads the vendor Excede data-dictionary catalog (dbo.Excede_Tables / dbo.Excede_Columns in
/// VVGBI_Integrations, populated by the Excede Dictionary Importer) over the default connection via
/// three-part names. This is the master source of business metadata for raw base objects, keyed by the
/// Excede Table.Column identity -- install-independent, so it applies to any Excede source.
/// </summary>
public sealed class ExcedeCatalogRepository
{
    /// <summary>The database hosting the dictionary catalog, reached by three-part name over the default connection.</summary>
    public const string CatalogDatabase = "VVGBI_Integrations";

    private readonly string _connectionString;

    public ExcedeCatalogRepository(string connectionString) => _connectionString = connectionString;

    public sealed record ExcedeTableMetadata(string TableName, string? BusinessName, string? Description, string? Grain);

    /// <summary><paramref name="FlagDecode"/> is the flag value->label decode ("value=label;...") from the catalog, or
    /// null for a non-flag column. It MUST be a constructor parameter (not an init property): Dapper populates a record
    /// via its constructor by name and ignores extra properties, so an init property would always come back null.</summary>
    public sealed record ExcedeColumnMetadata(string ColumnName, string? BusinessName, string? Description, string? FlagDecode = null, bool IsSensitive = false);

    /// <summary>
    /// True when the catalog has been deployed/populated (the Excede_Columns table exists). Callers use this
    /// to warn the user to run the importer rather than failing hard when the catalog is absent.
    /// </summary>
    public async Task<bool> CatalogExistsAsync()
    {
        await using var connection = new SqlConnection(_connectionString);
        var objectId = await connection.ExecuteScalarAsync<int?>(
            $"SELECT OBJECT_ID(N'{CatalogDatabase}.dbo.Excede_Columns', N'U');");
        return objectId.HasValue;
    }

    /// <summary>Table-level metadata for one Excede table, or null if the dictionary has no row for it.</summary>
    public async Task<ExcedeTableMetadata?> GetTableAsync(string tableName)
    {
        await using var connection = new SqlConnection(_connectionString);
        return await connection.QueryFirstOrDefaultAsync<ExcedeTableMetadata>(
            $"""
SELECT TableName, BusinessName, [Description], Grain
FROM {CatalogDatabase}.dbo.Excede_Tables
WHERE TableName = @tableName;
""",
            new { tableName });
    }

    /// <summary>Column-level business metadata for one Excede table, ordered by the dictionary ordinal.</summary>
    public async Task<IReadOnlyList<ExcedeColumnMetadata>> GetColumnsAsync(string tableName)
    {
        await using var connection = new SqlConnection(_connectionString);
        var rows = await connection.QueryAsync<ExcedeColumnMetadata>(
            $"""
SELECT ColumnName, BusinessName, [Description], FlagDecode, IsSensitive
FROM {CatalogDatabase}.dbo.Excede_Columns
WHERE TableName = @tableName
ORDER BY Ordinal, ColumnName;
""",
            new { tableName });
        return rows.ToList();
    }
}
