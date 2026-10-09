using System.Text;

namespace PipelineManager.Services;

/// <summary>
/// Derives the Silver ingestion proc names from a table name, matching the generator's convention
/// (BaseViewCreator): dbo.MergeExcede&lt;T&gt;, dbo.Get_&lt;T&gt;, staging.Merge_&lt;T&gt;, where T is the
/// table name sanitized to letters/digits/underscore (any other character becomes '_').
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

    public static string MergeExcedeProc(string table) => $"dbo.MergeExcede{SanitizeToken(table)}";

    public static string GetProc(string table) => $"dbo.Get_{SanitizeToken(table)}";

    public static string SilverSqlMergeProc(string table) => $"staging.Merge_{SanitizeToken(table)}";

    public static string SilverSqlStagingTable(string table) => $"staging.{SanitizeToken(table)}";

    public static string SilverSqlDboTable(string table) => $"dbo.{SanitizeToken(table)}";
}
