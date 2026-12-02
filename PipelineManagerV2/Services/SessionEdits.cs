using System;
using System.Collections.Generic;
using PipelineManagerV2.Models;

namespace PipelineManagerV2.Services;

/// <summary>
/// In-memory, session-scoped pending edits — the "generate from unsaved" store. Config edits (column include/exclude
/// choices) are kept HERE as the user works, NOT written to the database on every change. Generate (on the Deploy / CI-CD
/// node) reads from here so a preview reflects the edits, and Publish is the commit point that flushes them to the database.
/// Nothing here survives app restart: an experiment the user never Publishes is intentionally discarded, never persisted.
/// </summary>
public static class SessionEdits
{
    private static readonly Dictionary<string, List<ExcedeColumnChoice>> Columns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the table has pending (unsaved) column choices in this session.</summary>
    public static bool HasColumns(string table) => Columns.ContainsKey(table);

    /// <summary>The pending column choices for a table, or null if none are staged this session.</summary>
    public static List<ExcedeColumnChoice>? GetColumns(string table) =>
        Columns.TryGetValue(table, out var choices) ? choices : null;

    /// <summary>Stage the current column choices for a table (overwrites any prior staged set).</summary>
    public static void SetColumns(string table, List<ExcedeColumnChoice> choices) => Columns[table] = choices;

    /// <summary>Drop the staged column choices for a table — called after Publish flushes them to the database.</summary>
    public static void ClearColumns(string table) => Columns.Remove(table);

    // --- Parent-date / clustering / gold-mode config (generation inputs) — flushed to the DB on Publish ---
    private static readonly Dictionary<string, ExcedeTableParentConfig> ParentConfigs = new(StringComparer.OrdinalIgnoreCase);

    public static bool HasParentConfig(string table) => ParentConfigs.ContainsKey(table);
    public static ExcedeTableParentConfig? GetParentConfig(string table) =>
        ParentConfigs.TryGetValue(table, out var cfg) ? cfg : null;
    public static void SetParentConfig(string table, ExcedeTableParentConfig cfg) => ParentConfigs[table] = cfg;
    public static void ClearParentConfig(string table) => ParentConfigs.Remove(table);

    // --- Per-stage run config — flushed to the DB by the editor's "Save stages" button (runs read it) ---
    private static readonly Dictionary<string, List<ExcedeTableStage>> Stages = new(StringComparer.OrdinalIgnoreCase);

    public static bool HasStages(string table) => Stages.ContainsKey(table);
    public static List<ExcedeTableStage>? GetStages(string table) =>
        Stages.TryGetValue(table, out var rows) ? rows : null;
    public static void SetStages(string table, List<ExcedeTableStage> rows) => Stages[table] = rows;
    public static void ClearStages(string table) => Stages.Remove(table);
}
