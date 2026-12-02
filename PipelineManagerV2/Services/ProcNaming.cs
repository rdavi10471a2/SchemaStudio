using System.Text;

namespace PipelineManagerV2.Services;

/// <summary>
/// Derives the DMS02 (Azure SQL MI, VVG_Bronze) source-extract proc names stored in the control table and EXEC'd by
/// the Fabric pipeline. 3-part (VVG_Bronze.staging.name) so the MI connection reaches VVG_Bronze regardless of its
/// default database; all procs live in the staging schema. T is sanitized to letters/digits/underscore (any other
/// character becomes '_'). The lakehouse staging/bronze/silver table + notebook names live in LakehouseSparkGen.
/// </summary>
public static class ProcNaming
{
    private const string BronzeDatabase = "VVG_Bronze";
    private const string StagingSchema = "staging";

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

    public static string LoadProc(string table) => $"{BronzeDatabase}.{StagingSchema}.{SanitizeToken(table)}_Load";

    public static string GetChangesProc(string table) => $"{BronzeDatabase}.{StagingSchema}.{SanitizeToken(table)}_GetChanges";
}
