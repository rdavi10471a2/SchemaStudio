using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace PipelineManagerV2.Services;

/// <summary>
/// Name-based column EXCLUSION rules: a column whose NAME matches any active rule is auto-excluded from silver/gold (it
/// still lands in bronze — the full raw copy), independent of its data type. This complements the binary-LOB type
/// exclusion in <see cref="BronzeGen.IsBinaryType"/> — that catches secrets stored as blobs; this catches ones a plain
/// name gives away (e.g. a plaintext <c>Epassword varchar(10)</c> the type rule misses).
///
/// Each rule is a case-insensitive REGEX (a plain word matches as a substring, so "password" catches "Epassword"). The
/// active set is loaded from the control table (dbo._ExcedeETLColumnFilter) via <see cref="Configure"/> at startup and
/// after the rules editor saves. Until then — or if that load fails — a built-in SEED keeps "password" covered.
/// </summary>
public static class ColumnFilterRules
{
    private sealed record Compiled(Regex Regex, string Expression, string? Note);

    // Seed used before Configure() runs (or if the control table can't be read). Ensures "password" is always caught.
    private static readonly IReadOnlyList<(string Expression, string? Note)> Seed = new (string, string?)[]
    {
        ("password", "name contains 'password' (potential secret)")
    };

    private static IReadOnlyList<Compiled> _rules = Build(Seed);

    /// <summary>Replace the active rule set from the control table. Invalid regexes are skipped (never throws). An empty
    /// input means "no rules" — the operator cleared them; that is honored (nothing is excluded by name).</summary>
    public static void Configure(IEnumerable<(string Expression, string? Note)> rules) => _rules = Build(rules);

    /// <summary>The exclusion note if the column name matches an active rule; null if it matches none.</summary>
    public static string? Match(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return null;
        }

        foreach (var rule in _rules)
        {
            if (rule.Regex.IsMatch(columnName))
            {
                return "Excluded: " + (string.IsNullOrWhiteSpace(rule.Note)
                    ? $"name matches exclusion rule '{rule.Expression}'"
                    : rule.Note);
            }
        }

        return null;
    }

    private static IReadOnlyList<Compiled> Build(IEnumerable<(string Expression, string? Note)> rules)
    {
        var list = new List<Compiled>();
        foreach (var (expr, note) in rules)
        {
            if (string.IsNullOrWhiteSpace(expr))
            {
                continue;
            }
            try
            {
                var regex = new Regex(expr, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                list.Add(new Compiled(regex, expr, note));
            }
            catch (ArgumentException)
            {
                // Invalid regex in the control table — skip this rule rather than break the whole load.
            }
        }
        return list;
    }
}
