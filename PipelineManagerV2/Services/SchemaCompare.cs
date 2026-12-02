using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using PipelineManagerV2.Models;

namespace PipelineManagerV2.Services;

/// <summary>
/// Helpers for comparing a generated table/proc script against the live database. SQL Server (and the Fabric Warehouse)
/// keep NO original CREATE TABLE text or comments for a table -- only its columns -- so a faithful TABLE comparison is
/// COLUMNS ONLY. (Modules -- procs/views/functions -- are compared directly against OBJECT_DEFINITION instead, since the
/// database does store their exact text.) <see cref="DeployedColumnLines"/> renders the live columns in ordinal order and
/// <see cref="ColumnLinesOnly"/> strips the generated script to its column lines, so BOTH sides become ordered column
/// lists -- a column dropped from generation shows as a deletion in its original position, not relocated to the end -- and
/// neither side pretends the database stores DDL or comments.
/// </summary>
public static class SchemaCompare
{
    // The live table's columns as normalized "[Name] type NULL/NOT NULL" lines, in ORDINAL ORDER. Pairs with
    // ColumnLinesOnly on the generated side so both sides are ordered column lists that line up by position.
    public static string DeployedColumnLines(IReadOnlyList<DeployedColumn> liveColumns)
        => string.Join(Environment.NewLine, liveColumns.Select(c => $"[{c.Name}] {c.TypeSpec}"));

    private static readonly Regex NameAndType = new(@"^\[(?<name>[^\]]+)\]\s+(?<type>.+?)\s*$");

    // Parses a generated CREATE TABLE script into its ordered columns in the same shape the database returns
    // (DeployedColumn: name + "type NULL/NOT NULL"), reading the column lines ColumnLinesOnly isolates.
    public static IReadOnlyList<DeployedColumn> ParseTableColumns(string tableSql)
    {
        var cols = new List<DeployedColumn>();
        foreach (var line in ColumnLinesOnly(tableSql).Replace("\r\n", "\n").Split('\n'))
        {
            var m = NameAndType.Match(line);
            if (m.Success)
            {
                cols.Add(new DeployedColumn(m.Groups["name"].Value, m.Groups["type"].Value));
            }
        }
        return cols;
    }

    // The column-definition lines of a CREATE TABLE script, normalized (leading comma + indentation stripped) so a table
    // comparison shows ONLY the columns -- not the header comments, DROP, CREATE SCHEMA/TABLE, or PK constraint, none of
    // which the database actually stores.
    public static string ColumnLinesOnly(string tableSql)
    {
        var lines = new List<string>();
        foreach (var raw in tableSql.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith(","))
            {
                trimmed = trimmed[1..].TrimStart();
            }
            if (!trimmed.StartsWith("[") || trimmed.Contains("CONSTRAINT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            lines.Add(trimmed.TrimEnd());
        }
        return string.Join(Environment.NewLine, lines);
    }
}
