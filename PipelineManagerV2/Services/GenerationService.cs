using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PipelineManagerV2.Data;
using PipelineManagerV2.Models;
using SchemaStudio.Data.Repositories;

namespace PipelineManagerV2.Services;

/// <summary>
/// Reusable code generator: turns a table + its PERSISTED config (saved column choices in _ExcedeETLColumn, the
/// DateColumn/Lookback/parent-date on _ExcedeETLTable, the Excede dictionary business metadata) into the full artifact
/// set — DMS02 bronze SQL, gold warehouse SQL, and the lakehouse Spark notebook cells. This is the same plan the classic
/// MainWindow.Generate_Click assembles, lifted out so the tree shell's Deploy node can generate/preview/apply without the
/// classic window. Driven entirely by stored state (not transient UI), so it reproduces the same output anywhere.
/// </summary>
public sealed class GenerationService
{
    private const string BinaryExcludeNote = "Binary/LOB column — kept in bronze only, not surfaced to silver.";

    private readonly PipelineRepository _repo;
    private readonly string _excedeDatabase;
    private readonly string _bronzeDatabase;
    private readonly string _schemaStudio;

    public GenerationService(PipelineRepository repo, string excedeDatabase, string bronzeDatabase, string schemaStudioConnectionString)
    {
        _repo = repo;
        _excedeDatabase = excedeDatabase;
        _bronzeDatabase = bronzeDatabase;
        _schemaStudio = schemaStudioConnectionString;
    }

    /// <summary>The generated artifacts, grouped by target. Each <see cref="GeneratedArtifact"/> is (Title, Batches).</summary>
    public sealed record Result(
        IReadOnlyList<GeneratedArtifact> Dms02,
        IReadOnlyList<GeneratedArtifact> Warehouse,
        IReadOnlyList<GeneratedArtifact> NotebookCells,
        string NotebookName);

    public async Task<Result> GenerateAsync(string table, IReadOnlyList<ExcedeColumnChoice>? columnChoicesOverride = null,
        ExcedeTableParentConfig? parentConfigOverride = null)
    {
        var columns = await _repo.GetExcedeColumnsAsync(_excedeDatabase, table);

        // Overlay the Excede dictionary catalog: flag decode (silver emits a decoded sibling) + business name/description
        // (becomes each column's Delta COMMENT). Reference-only — never blocks generation if unreachable.
        var flagCatalog = await LoadCatalogColumnsAsync(table);
        columns = columns
            .Select(c => flagCatalog.TryGetValue(c.Name, out var meta)
                ? c with
                {
                    FlagDecode = !string.IsNullOrWhiteSpace(meta.FlagDecode) ? meta.FlagDecode : c.FlagDecode,
                    BusinessName = meta.BusinessName,
                    Description = meta.Description
                }
                : c)
            .ToList();

        var tableMeta = await LoadCatalogTableAsync(table);
        var pk = await _repo.GetExcedePrimaryKeyColumnsAsync(_excedeDatabase, table);

        // Silver surrogate keys: live FKs merged with the curated Schema Studio relationships, filtered to FK columns
        // present on this table, named like the Base View Creator (via SilverKeyPlanner).
        var columnNames = new HashSet<string>(columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        var foreignKeys = (await BuildMergedForeignKeysAsync(table))
            .Where(fk => fk.Columns.All(c => columnNames.Contains(c.Local)))
            .ToList();
        var surrogateKeys = SilverKeyPlanner.Build(table, pk, foreignKeys);

        // Exclusions come from the SAVED column choices (shared with the Columns node via _ExcedeETLColumn). PK columns
        // are always kept. A binary column not in the saved set is excluded as a safety net.
        // Column choices come from the session OVERRIDE when the Deploy node has pending (unsaved) edits — so a preview
        // reflects them — else from the saved set in the DB. Publish is what flushes the override to the DB.
        var tableId = await _repo.GetExcedeTableIdAsync(table);
        var saved = (columnChoicesOverride ?? await _repo.GetColumnChoicesAsync(tableId))
            .ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
        var pkKeep = new HashSet<string>(pk, StringComparer.OrdinalIgnoreCase);
        var excluded = new List<(BronzeColumn Column, string? Note)>();
        foreach (var col in columns)
        {
            if (pkKeep.Contains(col.Name))
            {
                continue;
            }
            if (saved.TryGetValue(col.Name, out var choice))
            {
                if (!choice.Included)
                {
                    excluded.Add((col, choice.ExcludeNote));
                }
            }
            else if (BronzeGen.IsBinaryType(col.SqlType) && !BronzeGen.IsRowVersion(col.Name))
            {
                excluded.Add((col, BinaryExcludeNote));
            }
        }

        // Date window + parent-date: from the persisted config on _ExcedeETLTable (edited in the Date window node). A fully
        // set parent-date supersedes the child's own date column, matching the classic window.
        // Parent-date / clustering / gold-mode come from the session OVERRIDE when the Deploy node has pending (unsaved) edits
        // — so a preview reflects them — else from the saved config in the DB. Publish flushes the override to the DB.
        var cfg = parentConfigOverride ?? await _repo.GetParentConfigAsync(table);
        string? dateColumn = string.IsNullOrWhiteSpace(cfg.DateColumn) ? null : cfg.DateColumn;
        var lookback = string.IsNullOrWhiteSpace(cfg.Lookback) ? BronzeGen.DefaultLookback : cfg.Lookback!;
        ParentDateFilter? parentDate = null;
        if (cfg.UseParentDate
            && !string.IsNullOrWhiteSpace(cfg.ParentTable)
            && !string.IsNullOrWhiteSpace(cfg.ChildKeyColumn)
            && !string.IsNullOrWhiteSpace(cfg.ParentKeyColumn)
            && !string.IsNullOrWhiteSpace(cfg.ParentWindowDateColumn))
        {
            parentDate = new ParentDateFilter(cfg.ParentTable!, cfg.ChildKeyColumn!, cfg.ParentKeyColumn!, cfg.ParentWindowDateColumn!);
            dateColumn = null;
        }

        var dms02 = BronzeGen.Build(_bronzeDatabase, table, columns, pk, dateColumn, lookback, parentDate);
        var warehouse = WarehouseGen.Build(table, columns, pk, surrogateKeys, excluded, dateColumn, lookback, cfg.GoldDropCreate);
        var cells = new List<GeneratedArtifact>
        {
            new("1 · Parameters", new[] { LakehouseSparkGen.BuildParameters(table) }),
            new("2 · Setup (schemas + window)", new[] { LakehouseSparkGen.BuildSetup(table, lookback) }),
            new("3 · Create bronze table", new[] { LakehouseSparkGen.BuildCreateBronze(table, columns) }),
            new("4 · Merge staging → bronze", new[] { LakehouseSparkGen.BuildMergeStagingToBronze(table, pk, columns) }),
            new("5 · Create silver table", new[] { LakehouseSparkGen.BuildCreateSilver(table, columns, excluded, surrogateKeys) }),
            new("6 · Merge bronze → silver", new[] { LakehouseSparkGen.BuildMergeBronzeToSilver(table, pk, columns, excluded, surrogateKeys, dateColumn, parentDate) }),
            new("7 · Set descriptions (comments)", new[] { LakehouseSparkGen.BuildComments(table, columns, excluded, surrogateKeys, tableMeta?.BusinessName, tableMeta?.Description, tableMeta?.Grain) }),
            new("8 · Run receipt (exit)", new[] { LakehouseSparkGen.BuildExitReceipt(table) }),
        };

        return new Result(dms02, warehouse, cells, LakehouseSparkGen.NotebookName(table));
    }

    // Live FKs merged with the curated Schema Studio relationships (reference-only — skipped if unreachable).
    private async Task<List<SilverForeignKey>> BuildMergedForeignKeysAsync(string table)
    {
        var merged = new List<SilverForeignKey>(await _repo.GetExcedeForeignKeysAsync(_excedeDatabase, table));
        var seen = new HashSet<string>(merged.Select(Signature), StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_schemaStudio))
        {
            try
            {
                var databases = await new DatabaseRepository(_schemaStudio).GetAllAsync();
                var databaseId = databases
                    .FirstOrDefault(d => string.Equals(d.DatabaseName, _excedeDatabase, StringComparison.OrdinalIgnoreCase))?.DatabaseId ?? 0;
                if (databaseId != 0)
                {
                    var relationships = await new DatabaseRelationshipRepository(_schemaStudio).GetByTableAsync(databaseId, "dbo", table);
                    foreach (var relationship in relationships)
                    {
                        if (relationship.Columns.Count == 0 ||
                            relationship.DiscoverySource.Contains("Child", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var fk = new SilverForeignKey(
                            relationship.TargetTableName,
                            relationship.Columns
                                .OrderBy(column => column.OrdinalPosition)
                                .Select(column => (column.SourceColumnName, column.TargetColumnName))
                                .ToList());
                        if (seen.Add(Signature(fk)))
                        {
                            merged.Add(fk);
                        }
                    }
                }
            }
            catch
            {
                // Schema Studio relationships are reference-only; absence never blocks generation.
            }
        }

        return merged;

        static string Signature(SilverForeignKey fk) =>
            fk.ReferencedTable + "::" + string.Join(",", fk.Columns.Select(c => c.Local));
    }

    private async Task<Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>> LoadCatalogColumnsAsync(string table)
    {
        var map = new Dictionary<string, ExcedeCatalogRepository.ExcedeColumnMetadata>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(_schemaStudio))
        {
            return map;
        }
        try
        {
            var catalog = new ExcedeCatalogRepository(_schemaStudio);
            if (!await catalog.CatalogExistsAsync())
            {
                return map;
            }
            foreach (var meta in await catalog.GetColumnsAsync(table))
            {
                map[meta.ColumnName] = meta;
            }
        }
        catch
        {
            // Business metadata is reference-only.
        }
        return map;
    }

    private async Task<ExcedeCatalogRepository.ExcedeTableMetadata?> LoadCatalogTableAsync(string table)
    {
        if (string.IsNullOrWhiteSpace(_schemaStudio))
        {
            return null;
        }
        try
        {
            var catalog = new ExcedeCatalogRepository(_schemaStudio);
            if (!await catalog.CatalogExistsAsync())
            {
                return null;
            }
            return await catalog.GetTableAsync(table);
        }
        catch
        {
            return null;   // business metadata is reference-only
        }
    }
}
