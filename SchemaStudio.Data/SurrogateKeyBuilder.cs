using System;
using System.Collections.Generic;

namespace SchemaStudio.Data;

/// <summary>
/// Builds Power BI single-column surrogate keys identically to the Base View Creator: a key is
/// CONCAT(SourceDB-expression, '|', part, '|', part, ...) where numeric columns are CAST to a right-sized
/// varchar and everything else passes through (CONCAT coalesces NULLs to '' and the delimiter guards
/// boundaries). Shared so the base view and PipelineManager's silver generation emit identical keys. Each key
/// column's resolved SQL type (post-UdtTypeResolver) drives the CAST and sizing.
/// </summary>
public static class SurrogateKeyBuilder
{
    public const string Suffix = "_SK_PBI";
    public const string Delimiter = "|";

    /// <summary>
    /// The CONCAT expression. <paramref name="sourceDbExpression"/> is emitted verbatim as the leading element
    /// (a column ref like <c>src.[SourceDB]</c>, or a quoted literal). <paramref name="qualify"/> turns a key
    /// column name into its qualified reference.
    /// </summary>
    public static string BuildExpression(
        string sourceDbExpression,
        IReadOnlyList<(string Column, string ResolvedType)> keyColumns,
        Func<string, string> qualify)
    {
        var parts = new List<string> { sourceDbExpression };
        foreach (var (column, resolvedType) in keyColumns)
        {
            parts.Add($"'{Delimiter}'");
            parts.Add(BuildPart(qualify(column), resolvedType).Expression);
        }

        return $"CONCAT({string.Join(", ", parts)})";
    }

    /// <summary>Output width: the SourceDB width plus, per key column, one delimiter and that column's rendered width.</summary>
    public static int BuildLength(int sourceDbLength, IEnumerable<string> keyResolvedTypes)
    {
        var length = sourceDbLength;
        foreach (var resolvedType in keyResolvedTypes)
        {
            length += Delimiter.Length + DescribeType(resolvedType).Length;
        }

        return length;
    }

    /// <summary>One surrogate part: numeric columns are CAST to a right-sized varchar; everything else passes through.</summary>
    public static (string Expression, int Length) BuildPart(string qualifiedColumn, string resolvedType)
    {
        var (isNumeric, length) = DescribeType(resolvedType);
        return isNumeric
            ? ($"CAST({qualifiedColumn} AS varchar({length}))", length)
            : (qualifiedColumn, length);
    }

    /// <summary>Classifies a resolved SQL type: whether it needs a numeric CAST, and its worst-case character width.</summary>
    public static (bool IsNumeric, int Length) DescribeType(string resolvedType)
    {
        var lower = (resolvedType ?? string.Empty).Trim().ToLowerInvariant();
        var baseName = lower;
        string? firstArg = null;
        var paren = lower.IndexOf('(');
        if (paren >= 0)
        {
            baseName = lower.Substring(0, paren).Trim();
            firstArg = lower.Substring(paren + 1).TrimEnd(')').Split(',')[0].Trim();
        }

        switch (baseName)
        {
            case "bit": return (true, 1);
            case "tinyint": return (true, 3);
            case "smallint": return (true, 6);
            case "int": return (true, 11);
            case "bigint": return (true, 20);
            case "smallmoney": return (true, 12);
            case "money": return (true, 21);
            case "real":
            case "float": return (true, 25);
            case "decimal":
            case "numeric":
            {
                var precision = int.TryParse(firstArg, out var p) ? p : 18;
                var scaled = lower.Contains(',') && !lower.TrimEnd(')').EndsWith(",0", StringComparison.Ordinal);
                return (true, precision + (scaled ? 1 : 0));
            }
            case "char":
            case "nchar":
            case "varchar":
            case "nvarchar":
                return (false, int.TryParse(firstArg, out var n) ? n : 128);
            case "sysname": return (false, 128);
            case "uniqueidentifier": return (false, 36);
            case "date": return (false, 10);
            case "time": return (false, 16);
            case "smalldatetime": return (false, 19);
            case "datetime": return (false, 23);
            case "datetime2": return (false, 27);
            case "datetimeoffset": return (false, 34);
            default: return (false, 128);
        }
    }
}
