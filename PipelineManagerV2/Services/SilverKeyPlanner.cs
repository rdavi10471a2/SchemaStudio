using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PipelineManagerV2.Models;
using SchemaStudio.Data;

namespace PipelineManagerV2.Services;

/// <summary>
/// One surrogate key to emit on the silver table: its output column name and the local columns that compose it.
/// <see cref="IsPrimaryKey"/> marks the table's own key (the others are foreign-key surrogates).
/// </summary>
public sealed record SilverSurrogate(
    string OutputName,
    IReadOnlyList<string> Columns,
    bool IsPrimaryKey);

/// <summary>
/// Plans the silver surrogate keys exactly as the Base View Creator does (BaseViewCreator.SeedSurrogateKeyCandidates),
/// so the base view and the silver table emit identically-named keys:
///  - one PK surrogate named {Table}_{PKcols}_SK_PBI, and
///  - one FK surrogate per relationship named after the referenced dimension's own key ({RefTable}_{RefKeyCols}_SK_PBI)
///    so a fact's FK column joins the dimension on an identically-named surrogate.
/// When this table has more than one FK to the same referenced key (role-playing), the local role column(s) are
/// appended to disambiguate. Naming (incl. SanitizeAliasToken) is kept verbatim with BVC.
/// </summary>
public static class SilverKeyPlanner
{
    // Shared polymorphic lookup tables: one physical table holding many categories, referenced from many columns. Their
    // referenced key is generic ([Id]), so naming an FK surrogate after the referenced key is meaningless and collides;
    // these are named after the SOURCE column instead (COLOOKUP_<SourceColumn>_SK_PBI).
    private static readonly HashSet<string> SharedLookupTables =
        new(StringComparer.OrdinalIgnoreCase) { "COLOOKUP" };

    private static bool IsSharedLookup(string? referencedTable) =>
        !string.IsNullOrWhiteSpace(referencedTable) && SharedLookupTables.Contains(referencedTable);

    public static IReadOnlyList<SilverSurrogate> Build(
        string tableName,
        IReadOnlyList<string> primaryKey,
        IReadOnlyList<SilverForeignKey> foreignKeys)
    {
        var keys = new List<SilverSurrogate>();

        if (primaryKey.Count > 0)
        {
            var pkName = $"{SanitizeAliasToken(tableName)}_{SanitizeAliasToken(string.Join("_", primaryKey))}{SurrogateKeyBuilder.Suffix}";
            keys.Add(new SilverSurrogate(pkName, primaryKey.ToList(), true));
        }

        // Role-playing detection: more than one FK to the SAME referenced key would collide on the dimension name,
        // so those get the local role column appended; everything else is named after the referenced key.
        var targetBaseCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Seed the PK's own base so a FK that resolves to the same base (e.g. a self-referencing FK to this table's key)
        // counts as role-playing and appends its local column -- instead of colliding with the PK surrogate's name.
        if (primaryKey.Count > 0)
        {
            targetBaseCounts[$"{SanitizeAliasToken(tableName)}_{SanitizeAliasToken(string.Join("_", primaryKey))}"] = 1;
        }

        foreach (var fk in foreignKeys)
        {
            if (fk.Columns.Count == 0)
            {
                continue;
            }

            var baseName = BuildTargetBase(fk);
            targetBaseCounts[baseName] = targetBaseCounts.TryGetValue(baseName, out var existing) ? existing + 1 : 1;
        }

        foreach (var fk in foreignKeys)
        {
            var localColumns = fk.Columns.Select(pair => pair.Local).ToList();
            if (localColumns.Count == 0)
            {
                continue;
            }

            string outputName;
            if (IsSharedLookup(fk.ReferencedTable))
            {
                // Shared polymorphic lookup (COLOOKUP): the referenced key is generic, so name by the SOURCE column --
                // COLOOKUP_<SourceColumn>_SK_PBI -- so you always know which column it came from, even with only one.
                outputName = $"{SanitizeAliasToken(fk.ReferencedTable)}_{SanitizeAliasToken(string.Join("_", localColumns))}{SurrogateKeyBuilder.Suffix}";
            }
            else
            {
                // Normal dimension: name after the referenced key so the fact's FK matches the dimension's own surrogate;
                // role-playing (2+ FKs to the same key) appends the local role column to disambiguate.
                var targetBase = BuildTargetBase(fk);
                var isRolePlaying = targetBaseCounts.TryGetValue(targetBase, out var baseCount) && baseCount > 1;
                outputName = isRolePlaying
                    ? $"{targetBase}_{SanitizeAliasToken(string.Join("_", localColumns))}{SurrogateKeyBuilder.Suffix}"
                    : $"{targetBase}{SurrogateKeyBuilder.Suffix}";
            }

            keys.Add(new SilverSurrogate(outputName, localColumns, false));
        }

        // Safety net: never emit two columns with the same name (SQL rejects duplicate column names, which breaks every
        // downstream object). Role-playing/COLOOKUP naming above keeps genuinely-distinct keys distinct; this only
        // collapses an exact-duplicate output name, keeping the first occurrence.
        return keys
            .GroupBy(k => k.OutputName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    // {ReferencedTable}_{ReferencedKeyColumns}: the base of the referenced dimension's own surrogate name, so a fact
    // FK pointing at that key can be named identically for a self-evident Power BI join.
    private static string BuildTargetBase(SilverForeignKey fk)
    {
        var referencedColumns = fk.Columns
            .Select(pair => pair.Referenced)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        if (referencedColumns.Count == 0)
        {
            referencedColumns = fk.Columns.Select(pair => pair.Local).ToList();
        }

        return $"{SanitizeAliasToken(fk.ReferencedTable)}_{SanitizeAliasToken(string.Join("_", referencedColumns))}";
    }

    // Verbatim from BaseViewCreator.SanitizeAliasToken: every non-alphanumeric/underscore character becomes '_',
    // then outer underscores are trimmed.
    private static string SanitizeAliasToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character == '_'
                ? character
                : '_');
        }

        var alias = builder.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(alias) ? string.Empty : alias;
    }
}
