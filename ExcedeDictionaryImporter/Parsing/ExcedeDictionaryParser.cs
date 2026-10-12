using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using ExcedeDictionaryImporter.Models;

namespace ExcedeDictionaryImporter.Parsing;

public sealed class ExcedeDictionaryParseResult
{
    public List<ExcedeTable> Tables { get; } = new();
    public List<ExcedeColumn> Columns { get; } = new();
}

/// <summary>
/// Parses the EXCEDE data-dictionary HTML into table + column metadata. Tables only (kind == "Table");
/// views are skipped. Each table is a &lt;section class="tbl"&gt; carrying the name (h3), module (.badge),
/// description (p.purpose), grain/primary-key (.meta), and a columns table whose rows give column name
/// (td.c-name) and description (td.c-desc). Type/null/default/key cells are ignored on purpose.
/// </summary>
public static class ExcedeDictionaryParser
{
    public static ExcedeDictionaryParseResult Parse(string html)
    {
        var result = new ExcedeDictionaryParseResult();
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var sections = doc.DocumentNode.SelectNodes(
            "//section[contains(concat(' ', normalize-space(@class), ' '), ' tbl ')]");
        if (sections is null)
        {
            return result;
        }

        foreach (var section in sections)
        {
            var kind = Text(section.SelectSingleNode(".//span[contains(@class,'kind')]"));
            if (!string.Equals(kind, "Table", StringComparison.OrdinalIgnoreCase))
            {
                continue; // tables only -- skip views
            }

            var tableName = Text(section.SelectSingleNode(".//div[contains(@class,'tbl-head')]//h3"));
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            var module = Text(section.SelectSingleNode(".//span[contains(@class,'badge')]"));
            var description = Text(section.SelectSingleNode(".//p[contains(@class,'purpose')]"));
            var (grain, primaryKey) = ParseMeta(section);

            result.Tables.Add(new ExcedeTable
            {
                TableName = tableName!,
                Module = module,
                BusinessName = ExcedeNameConventions.TableBusinessName(tableName!, module, description),
                Description = description,
                Grain = grain,
                PrimaryKey = primaryKey
            });

            // The first <table> in the section is the column grid (any later one is Indexes).
            var columnTable = section.SelectSingleNode(".//table");
            var rows = columnTable?.SelectNodes(".//tbody/tr");
            if (rows is null)
            {
                continue;
            }

            var ordinal = 0;
            foreach (var row in rows)
            {
                var columnName = Text(row.SelectSingleNode("./td[contains(@class,'c-name')]"));
                if (string.IsNullOrWhiteSpace(columnName))
                {
                    continue;
                }

                result.Columns.Add(new ExcedeColumn
                {
                    TableName = tableName!,
                    ColumnName = columnName!,
                    Ordinal = ++ordinal,
                    BusinessName = ExcedeNameConventions.ColumnBusinessName(columnName!),
                    Description = Text(row.SelectSingleNode("./td[contains(@class,'c-desc')]"))
                });
            }
        }

        return result;
    }

    private static (string? Grain, string? PrimaryKey) ParseMeta(HtmlNode section)
    {
        string? grain = null;
        string? primaryKey = null;

        var metaDivs = section.SelectNodes(".//div[contains(@class,'meta')]/div");
        if (metaDivs is null)
        {
            return (grain, primaryKey);
        }

        foreach (var div in metaDivs)
        {
            var label = Text(div.SelectSingleNode("./i"));
            if (string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            // Value = the div's text excluding the <i> label node.
            var value = Clean(string.Concat(div.ChildNodes
                .Where(n => !string.Equals(n.Name, "i", StringComparison.OrdinalIgnoreCase))
                .Select(n => n.InnerText)));

            switch (label!.Trim().ToLowerInvariant())
            {
                case "grain":
                    grain = value;
                    break;
                case "primary key":
                    primaryKey = value;
                    break;
            }
        }

        return (grain, primaryKey);
    }

    private static string? Text(HtmlNode? node) => node is null ? null : Clean(node.InnerText);

    private static string? Clean(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var text = System.Net.WebUtility.HtmlDecode(raw);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length == 0 ? null : text;
    }
}
