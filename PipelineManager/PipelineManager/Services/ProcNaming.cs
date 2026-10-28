using System.Text;

namespace PipelineManager.Services;

/// <summary>
/// Derives the object names stored in the control table and EXEC'd by the Fabric pipeline. DMS02 (Azure SQL MI)
/// procs are 3-part (VVG_Bronze.staging.name) so the MI connection reaches VVG_Bronze regardless of its default
/// database. The Fabric SQL DB bronze/silver objects are 2-part (schema.object) -- Fabric SQL DB does NOT support
/// 3-part / database-qualified references, and the catalog is implied by the connection. ALL procs live in the
/// staging schema; the SQL DB bronze table lives in the bronze schema and the silver table in silver (dbo unused).
/// T is the table name sanitized to letters/digits/underscore (any other character becomes '_').
/// </summary>
public static class ProcNaming
{
    public static string SanitizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        }

        return builder.ToString();
    }

    private const string BronzeDatabase = "VVG_Bronze";               // on-prem DMS02 bronze (Azure SQL MI -- 3-part OK)
    private const string StagingSchema = "staging";                   // all procs live here for consistency

    // DMS02 (on-prem VVG_Bronze) source extract -- procs in the staging schema, 3-part names.
    public static string LoadProc(string table) => $"{BronzeDatabase}.{StagingSchema}.{SanitizeToken(table)}_Load";

    public static string GetChangesProc(string table) => $"{BronzeDatabase}.{StagingSchema}.{SanitizeToken(table)}_GetChanges";

    // Fabric SQL DB bronze (step 2): staging landing table, bronze target (bronze schema), merge proc (staging).
    // 2-part (schema.object) -- Fabric SQL DB rejects 3-part names; the catalog is implied by the connection.
    public static string FabricStagingTable(string table) => $"{StagingSchema}.{SanitizeToken(table)}";

    public static string FabricBronzeTable(string table) => $"bronze.{SanitizeToken(table)}";

    public static string FabricMergeProc(string table) => $"{StagingSchema}.{SanitizeToken(table)}_Merge";

    // Fabric SQL DB silver (step 3): table in the silver schema, merge proc in staging -- 2-part, same reason.
    public static string SilverTable(string table) => $"silver.{SanitizeToken(table)}";

    public static string SilverMergeProc(string table) => $"{StagingSchema}.{SanitizeToken(table)}_MergeSilver";

    // Silver -> gold feed: the windowed read of silver (incl. the surrogate keys) the gold Copy sources. Fabric SQL DB,
    // 2-part. Lives in the SQL DB (silver's engine) so the pipeline Copy reads it LIVE into the gold warehouse staging.
    public static string SilverGetChangesProc(string table) => $"{StagingSchema}.{SanitizeToken(table)}_GetChangesSilver";

    // Gold (Fabric Warehouse, step 4): Copy landing table, gold table, warehouse-local merge proc. 2-part -- the
    // Warehouse rejects 3-part / database-qualified references; the catalog is implied by the connection.
    public static string GoldStagingTable(string table) => $"{StagingSchema}.{SanitizeToken(table)}";

    public static string GoldTable(string table) => $"dbo.{SanitizeToken(table)}";

    public static string GoldMergeWHProc(string table) => $"{StagingSchema}.{SanitizeToken(table)}_MergeWH";

    // Legacy Fabric Warehouse names -- retired with the Warehouse pipeline type (removed in the demolition pass).
    public static string WarehouseMergeProc(string table) => $"staging.{SanitizeToken(table)}_Merge";

    public static string WarehouseTable(string table) => $"dbo.{SanitizeToken(table)}";
}
