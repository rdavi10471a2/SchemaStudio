using System.Text;

namespace PipelineManager.Services;

/// <summary>
/// Derives the object names from a table name, matching the generator's convention (BaseViewCreator): the
/// on-prem bronze procs (&lt;t&gt;_Load, &lt;t&gt;_GetChanges) and the Fabric Warehouse staging/dbo tables +
/// staging merge proc. T is the table name sanitized to letters/digits/underscore (any other character
/// becomes '_').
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

    // The on-prem bronze database the Load/GetChanges procs live in. Fully-qualify them so the pipeline resolves
    // them no matter what the on-prem connection's default database is (it may still default to VVG_Silver).
    private const string BronzeDatabase = "VVG_Bronze";

    // On-prem bronze procs -- table name first so objects group by table in object explorer.
    public static string LoadProc(string table) => $"{BronzeDatabase}.dbo.{SanitizeToken(table)}_Load";

    public static string GetChangesProc(string table) => $"{BronzeDatabase}.dbo.{SanitizeToken(table)}_GetChanges";

    // Fabric Warehouse objects. The merge proc lives in the staging schema alongside the staging table.
    public static string WarehouseMergeProc(string table) => $"staging.{SanitizeToken(table)}_Merge";

    public static string WarehouseTable(string table) => $"dbo.{SanitizeToken(table)}";
}
