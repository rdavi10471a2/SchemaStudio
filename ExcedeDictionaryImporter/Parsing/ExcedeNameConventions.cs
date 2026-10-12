using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExcedeDictionaryImporter.Parsing;

/// <summary>
/// Best-effort business-name construction from Excede's naming conventions (module prefixes + role
/// suffixes from the dictionary's "Conventions" section) plus common column abbreviations. Descriptions
/// are authoritative and stored verbatim; these names are a reviewable first-pass draft -- refine the
/// maps below as curation proceeds.
/// </summary>
public static class ExcedeNameConventions
{
    private static readonly (string Code, string Name)[] Prefixes =
    {
        ("CCPRO", "Card Processing"), ("MISC", "Other"), ("DCS", "Dealer Communications"),
        ("AC", "Accounting"), ("CO", "Company"), ("DI", "Data Interface"), ("FL", "Fuel"),
        ("LR", "Lease & Rental"), ("PP", "ProcedePay"), ("PT", "Parts"), ("SV", "Service"), ("VH", "Vehicle"),
    };

    private static readonly (string Code, string Word)[] Suffixes =
    {
        ("SLS", "Sales"), ("PUR", "Purchase"), ("ITM", "Line Item"), ("OPS", "Operation"),
        ("TYP", "Type"), ("CTL", "Control"), ("PRI", "Pricing"), ("COD", "Code"), ("ADJ", "Adjustment"),
        ("TRF", "Transfer"), ("TAX", "Tax"), ("SEC", "Security"), ("SUM", "Summary"), ("HIS", "History"),
        ("SER", "Serial"), ("VIN", "Vehicle"), ("LBR", "Labor"), ("PRD", "Period"), ("FYR", "Fiscal Year"),
    };

    private static readonly Dictionary<string, string> Abbrev = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Id"] = "Id", ["Nbr"] = "Number", ["Amt"] = "Amount", ["Qty"] = "Quantity", ["Pct"] = "Percent",
        ["Dt"] = "Date", ["Desc"] = "Description", ["Addr"] = "Address", ["Ph"] = "Phone",
        ["Acct"] = "Account", ["Rte"] = "Route", ["Cus"] = "Customer", ["Ven"] = "Vendor",
        ["Emp"] = "Employee", ["Unt"] = "Unit", ["Bnk"] = "Bank", ["Dep"] = "Deposit", ["Mem"] = "Memo",
        ["Chk"] = "Check", ["Typ"] = "Type", ["Cur"] = "Currency", ["Exch"] = "Exchange",
        ["Je"] = "Journal Entry", ["Prd"] = "Period", ["Trm"] = "Term", ["Seq"] = "Sequence",
        ["Prc"] = "Price", ["Db"] = "Debit", ["Cr"] = "Credit", ["Beg"] = "Beginning",
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "that", "which", "for", "to", "of", "in", "on", "with", "and", "or", "by",
        "as", "where", "used", "from", "per", "at", "its", "this", "each", "holds", "moves", "one",
    };

    public static string TableBusinessName(string tableName, string? module, string? description)
    {
        var fromDescription = LeadingNounPhrase(description);
        return !string.IsNullOrWhiteSpace(fromDescription) ? fromDescription! : DecodeName(tableName, module);
    }

    public static string ColumnBusinessName(string columnName)
    {
        var words = SplitTokens(columnName)
            .Select(t => Abbrev.TryGetValue(t, out var full) ? full : TitleWord(t));
        return string.Join(" ", words);
    }

    private static string? LeadingNounPhrase(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var text = description.Trim();
        var period = text.IndexOf(". ", StringComparison.Ordinal);
        if (period > 0)
        {
            text = text.Substring(0, period);
        }

        var words = text.Split(new[] { ' ', ',', ';', ':', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var taken = new List<string>();
        foreach (var word in words)
        {
            if (taken.Count > 0 && StopWords.Contains(word))
            {
                break;
            }

            taken.Add(word);
            if (taken.Count >= 6)
            {
                break;
            }
        }

        return taken.Count == 0 ? null : TitleCase(string.Join(" ", taken));
    }

    private static string DecodeName(string tableName, string? module)
    {
        var prefix = Prefixes.FirstOrDefault(p => tableName.StartsWith(p.Code, StringComparison.OrdinalIgnoreCase));
        var remainder = prefix.Code != null ? tableName.Substring(prefix.Code.Length) : tableName;

        var suffix = Suffixes.FirstOrDefault(s =>
            remainder.Length > s.Code.Length && remainder.EndsWith(s.Code, StringComparison.OrdinalIgnoreCase));
        var root = suffix.Code != null ? remainder.Substring(0, remainder.Length - suffix.Code.Length) : remainder;

        var parts = new List<string>();
        var moduleName = !string.IsNullOrWhiteSpace(module) ? module : prefix.Name;
        if (!string.IsNullOrWhiteSpace(moduleName))
        {
            parts.Add(moduleName!);
        }

        if (!string.IsNullOrWhiteSpace(root))
        {
            parts.Add(root!.ToUpperInvariant());
        }

        if (suffix.Word != null)
        {
            parts.Add(suffix.Word);
        }

        return parts.Count > 0 ? string.Join(" ", parts) : tableName;
    }

    private static IEnumerable<string> SplitTokens(string s)
    {
        var spaced = Regex.Replace(
            s,
            @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])|(?<=[A-Z])(?=[A-Z][a-z])",
            " ");
        return spaced.Split(new[] { ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
    }

    private static string TitleWord(string word) =>
        word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word.Substring(1).ToLowerInvariant();

    private static string TitleCase(string text) =>
        string.Join(" ", text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(TitleWord));
}
