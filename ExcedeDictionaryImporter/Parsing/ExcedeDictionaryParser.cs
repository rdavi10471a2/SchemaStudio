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

                var descCell = row.SelectSingleNode("./td[contains(@class,'c-desc')]");
                var columnDescription = Text(descCell);
                var (isFlag, isTernary, flagDecode) = ClassifyFlag(columnName!, descCell);

                result.Columns.Add(new ExcedeColumn
                {
                    TableName = tableName!,
                    ColumnName = columnName!,
                    Ordinal = ++ordinal,
                    BusinessName = ExcedeNameConventions.ColumnBusinessName(columnName!),
                    Description = columnDescription,
                    IsFlag = isFlag,
                    IsTernary = isTernary,
                    FlagDecode = flagDecode,
                    IsSensitive = IsSensitiveColumn(columnName, columnDescription)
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

    // Flag columns whose codes have a documented, install-independent meaning -> auto-generate labelled decodes instead
    // of Y/N or blank templates. Posted is the ONLY tri-state flag; -1 = Locked (locked during posting -- per the DBA;
    // the dictionary gotcha implies "voided", but the DBA's live-system meaning wins), 0 = Unposted, 1 = Posted. Driven
    // by the actual values, so binary (0,1) and tri-state (-1,0,1) Posted both decode. Extend as documented codes arise.
    private static readonly Dictionary<string, Dictionary<string, string>> KnownFlagLabels =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Posted"] = new(StringComparer.Ordinal) { ["-1"] = "Locked", ["0"] = "Unposted", ["1"] = "Posted" }
        };

    // Classifies a column's "Flag: ..." enum and builds its value->label decode. IsFlag = the description carries a
    // flag enum (vs "Values: ..." for a lookup). IsTernary = 3+ values. Decode: a known labelling for documented
    // columns (Posted), else "0=N;1=Y" for a binary 0/1 flag, else blank labels to be curated.
    private static (bool IsFlag, bool IsTernary, string? FlagDecode) ClassifyFlag(string columnName, HtmlNode? descCell)
    {
        var enumText = Text(descCell?.SelectSingleNode(".//div[contains(@class,'enum')]"));
        if (enumText is null || !enumText.StartsWith("Flag", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, null);
        }

        var colon = enumText.IndexOf(':');
        var values = (colon >= 0 ? enumText[(colon + 1)..] : string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0)
        {
            return (true, false, null);
        }

        string decode;
        if (KnownFlagLabels.TryGetValue(columnName, out var labels))
        {
            decode = string.Join(";", values.Select(v => $"{v}={(labels.TryGetValue(v, out var label) ? label : string.Empty)}"));
        }
        else if (values.Length == 2 && values.Contains("0") && values.Contains("1"))
        {
            decode = "0=N;1=Y";
        }
        else
        {
            decode = string.Join(";", values.Select(v => $"{v}="));   // unknown non-binary -> blank labels, curate
        }

        return (true, values.Length >= 3, decode);
    }

    // SPI detection keyed on the dictionary's DELIBERATE sensitivity directive in the column description, not loose
    // keywords (which over-matched: TaxId is a tax CODE, AcctNbr a vendor ref, "Sensitivity" a visibility flag...).
    // Catches SSN, spouse SSN, date of birth, card number -- and any future column the author flags the same way.
    // A HINT for codegen auto-exclude from silver/gold, overridable via IsCurated in the catalog.
    private static bool IsSensitiveColumn(string? columnName, string? description)
    {
        var name = columnName?.ToLowerInvariant() ?? "";
        var desc = description?.ToLowerInvariant() ?? "";

        // The author's explicit per-column directive: "Sensitive personal data: mask or omit..." (SSN/DOB) and
        // "Sensitive: ... masked or tokenised, and never surface it..." (card number).
        if (desc.Contains("sensitive personal data")
            || desc.Contains("sensitive:")
            || desc.Contains("mask or omit")
            || desc.Contains("masked or tokenis")
            || desc.Contains("never surface it"))
        {
            return true;
        }

        // Secrets/identifiers the dict may describe plainly (e.g. Password = "Stored credential...") -- matched by
        // unambiguous name so one can never slip through on a bland description. These names have no benign use.
        if (name.Contains("password") || name.Contains("passwd")
            || name == "ssn" || name.Contains("cardnbr") || name.Contains("ccnbr"))
        {
            return true;
        }

        return false;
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
