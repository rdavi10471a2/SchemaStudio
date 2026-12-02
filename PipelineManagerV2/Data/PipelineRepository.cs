using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using PipelineManagerV2.Models;
using SchemaStudio.Data;

namespace PipelineManagerV2.Data;

/// <summary>
/// Dapper data access for the lakehouse control tables (dbo._Pipeline_Lakehouse / dbo._PipelineTable_Lakehouse), the
/// shared Excede ETL catalog (dbo._ExcedeETLTable / dbo._ExcedeETLColumn), and the Excede source introspection
/// (table names, columns, PK, FKs) -- all on the VVG_Bronze connection. ExecuteBatchesAsync runs the generated DMS02
/// bronze DDL/procs (the Apply buttons). Lakehouse-only: no FSQL / gold methods.
/// </summary>
public sealed class PipelineRepository
{
    private readonly string _connectionString;
    private readonly string? _accessToken;

    public PipelineRepository(string connectionString) : this(connectionString, null) { }

    /// <summary>When <paramref name="accessToken"/> is supplied, every connection authenticates with that Azure AD access
    /// token instead of the connection string's own auth -- used to reach a Fabric SQL analytics endpoint with the signed-in
    /// user's token. The connection string must then carry NO auth (just Server / Database / Encrypt).</summary>
    public PipelineRepository(string connectionString, string? accessToken)
    {
        _connectionString = connectionString;
        _accessToken = accessToken;
    }

    private SqlConnection Open()
    {
        var cn = new SqlConnection(_connectionString);
        if (!string.IsNullOrEmpty(_accessToken)) cn.AccessToken = _accessToken;
        return cn;
    }

    public async Task TestConnectionAsync()
    {
        await using var cn = Open();
        await cn.OpenAsync();
        await cn.ExecuteScalarAsync<int>("SELECT 1;");
    }

    /// <summary>Synchronous connectivity probe with a SHORT connect timeout — for the startup gate, which runs before the
    /// WPF message loop (so a sync call avoids any dispatcher-deadlock). Throws if the database can't be reached.</summary>
    public void TestConnection()
    {
        var cs = new SqlConnectionStringBuilder(_connectionString) { ConnectTimeout = 5 }.ConnectionString;
        using var cn = new SqlConnection(cs);
        cn.Open();
        cn.ExecuteScalar<int>("SELECT 1;");
    }

    /// <summary>
    /// Executes generated DDL/proc batches against the bronze connection, each as its own command (CREATE OR
    /// ALTER PROCEDURE must be the first statement in its batch). Operator-initiated via the Apply buttons.
    /// </summary>
    public async Task ExecuteBatchesAsync(IEnumerable<string> batches)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch))
            {
                continue;
            }

            await using var cmd = cn.CreateCommand();
            cmd.CommandText = batch;
            cmd.CommandTimeout = 180;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Returns the object names that do NOT exist in this database (via OBJECT_ID) -- used to badge the generated DMS02 /
    /// warehouse artifact tabs as deployed (exists) vs missing. Names may be 2-part (schema.object) or 3-part
    /// (db.schema.object); OBJECT_ID resolves both against the connection's current database.
    /// </summary>
    public async Task<List<string>> GetMissingObjectsAsync(IEnumerable<string> names)
    {
        var missing = new List<string>();
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())
        {
            var id = await cn.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@name);", new { name });
            if (id is null)
            {
                missing.Add(name);
            }
        }

        return missing;
    }

    /// <summary>The exact deployed text of a MODULE (stored proc, view, function) via OBJECT_DEFINITION -- comments included
    /// verbatim. Null when the name isn't a module (e.g. a table) or doesn't exist. Resolves 2- or 3-part names.</summary>
    public async Task<string?> GetModuleDefinitionAsync(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return null;
        }

        await using var cn = Open();
        await cn.OpenAsync();
        return await cn.ExecuteScalarAsync<string?>(
            "SELECT OBJECT_DEFINITION(OBJECT_ID(@objectName));", new { objectName });
    }

    /// <summary>The deployed columns of a table (name + a "type NULL/NOT NULL" spec) in ordinal order, from the catalog.
    /// Empty when the name isn't a visible table. SQL keeps no original CREATE TABLE text, so a table compare is columns-only.</summary>
    public async Task<List<DeployedColumn>> GetDeployedTableColumnsAsync(string objectName, bool caseInsensitive = false)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return new List<DeployedColumn>();
        }

        var (schema, name) = SplitObjectName(objectName);
        // The Fabric lakehouse SQL analytics endpoint uses a case-SENSITIVE collation, and Spark stores its Delta table
        // names lowercase -- so an exact match on "COEMP" misses "coemp". caseInsensitive compares UPPER() on both sides.
        var where = caseInsensitive
            ? "WHERE UPPER(TABLE_SCHEMA) = UPPER(@schema) AND UPPER(TABLE_NAME) = UPPER(@name)"
            : "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @name";
        await using var cn = Open();
        await cn.OpenAsync();
        var columns = await cn.QueryAsync<CatalogColumn>(
            $@"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, IS_NULLABLE
              FROM INFORMATION_SCHEMA.COLUMNS
              {where}
              ORDER BY ORDINAL_POSITION;", new { schema, name });
        return columns.Select(c =>
        {
            var nullSpec = string.Equals(c.IS_NULLABLE, "NO", System.StringComparison.OrdinalIgnoreCase) ? "NOT NULL" : "NULL";
            return new DeployedColumn(c.COLUMN_NAME, $"{FormatCatalogType(c)} {nullSpec}");
        }).ToList();
    }

    // Splits "schema.name" (bracketed or not; 2- or 3-part) into (schema, name), defaulting to dbo. A 3-part name's leading
    // database is dropped -- INFORMATION_SCHEMA resolves against the connection's current database.
    private static (string Schema, string Name) SplitObjectName(string objectName)
    {
        var parts = objectName.Replace("[", "").Replace("]", "").Split('.');
        return parts.Length >= 2 ? (parts[^2], parts[^1]) : ("dbo", parts[^1]);
    }

    private static string FormatCatalogType(CatalogColumn c)
    {
        var t = c.DATA_TYPE.ToLowerInvariant();
        switch (t)
        {
            case "varchar":
            case "char":
            case "nvarchar":
            case "nchar":
            case "varbinary":
            case "binary":
                var len = c.CHARACTER_MAXIMUM_LENGTH == -1 ? "max" : (c.CHARACTER_MAXIMUM_LENGTH?.ToString() ?? "1");
                return $"{t}({len})";
            case "decimal":
            case "numeric":
                return $"{t}({c.NUMERIC_PRECISION},{c.NUMERIC_SCALE})";
            default:
                return t;
        }
    }

    // Row shape for the INFORMATION_SCHEMA.COLUMNS reconstruction query (Dapper maps by column name).
    private sealed class CatalogColumn
    {
        public string COLUMN_NAME { get; set; } = "";
        public string DATA_TYPE { get; set; } = "";
        public int? CHARACTER_MAXIMUM_LENGTH { get; set; }
        public byte? NUMERIC_PRECISION { get; set; }
        public int? NUMERIC_SCALE { get; set; }
        public string IS_NULLABLE { get; set; } = "YES";
    }

    // ---- Lakehouse pipelines (dbo._Pipeline_Lakehouse / dbo._PipelineTable_Lakehouse) ----

    public async Task<List<Pipeline>> GetPipelinesLakehouseAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<Pipeline>(
            "SELECT PipelineId, PipelineName, WorkspaceName, RunSeq, Enabled FROM dbo.[_Pipeline_Lakehouse] ORDER BY RunSeq, PipelineName;");
        return rows.ToList();
    }

    public async Task SavePipelineLakehouseAsync(Pipeline pipeline)
    {
        await using var cn = Open();
        if (pipeline.PipelineId == 0)
        {
            pipeline.PipelineId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_Pipeline_Lakehouse] (PipelineName, WorkspaceName, RunSeq, Enabled)
                  OUTPUT INSERTED.PipelineId
                  VALUES (@PipelineName, @WorkspaceName, @RunSeq, @Enabled);", pipeline);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_Pipeline_Lakehouse]
                  SET PipelineName = @PipelineName, WorkspaceName = @WorkspaceName,
                      RunSeq = @RunSeq, Enabled = @Enabled
                  WHERE PipelineId = @PipelineId;", pipeline);
        }
    }

    public async Task DeletePipelineLakehouseAsync(int pipelineId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_Pipeline_Lakehouse] WHERE PipelineId = @pipelineId;", new { pipelineId });
    }

    public async Task<int> GetTableCountForPipelineLakehouseAsync(string pipelineName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int>(
            @"SELECT COUNT(*)
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_Pipeline_Lakehouse] p ON p.PipelineId = t.PipelineId
              WHERE p.PipelineName = @pipelineName;", new { pipelineName });
    }

    // A membership row joined to its pipeline and to the Excede ETL catalog (for the table name). The lakehouse object
    // names live on the membership row itself.
    public async Task<List<PipelineTableLakehouse>> GetTablesLakehouseAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<PipelineTableLakehouse>(
            @"SELECT t.PipelineTableId, t.PipelineId, p.PipelineName, t.TableId, e.TableName AS BronzeTableName,
                     t.GroupSeq,
                     t.Dms02LoadProc, t.Dms02GetChangesProc, t.LakehouseStagingTable, t.LakehouseBronzeTable,
                     t.LakehouseSilverTable, t.NotebookName, t.NotebookId, t.ManuallyEdited, t.ManualEditNote
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_Pipeline_Lakehouse] p ON p.PipelineId = t.PipelineId
              JOIN dbo.[_ExcedeETLTable]     e ON e.TableId    = t.TableId
              ORDER BY p.PipelineName, t.GroupSeq, e.TableName;");
        return rows.ToList();
    }

    // Persists a table's membership in a lakehouse pipeline. Resolves/creates the shared catalog row for the name (to
    // get TableId -- the lakehouse object names themselves are stored on the membership row), then upserts the membership.
    public async Task SaveTableLakehouseAsync(PipelineTableLakehouse table)
    {
        table.TableId = await EnsureExcedeTableIdAsync(table.BronzeTableName);
        await EnsureTableStagesAsync(table.TableId);

        await using var cn = Open();
        if (table.PipelineTableId == 0)
        {
            var existingId = await cn.ExecuteScalarAsync<int?>(
                "SELECT PipelineTableId FROM dbo.[_PipelineTable_Lakehouse] WHERE PipelineId = @PipelineId AND TableId = @TableId;",
                table);
            if (existingId is int found)
            {
                table.PipelineTableId = found;
            }
        }

        if (table.PipelineTableId == 0)
        {
            table.PipelineTableId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_PipelineTable_Lakehouse]
                      (PipelineId, TableId, GroupSeq,
                       Dms02LoadProc, Dms02GetChangesProc, LakehouseStagingTable, LakehouseBronzeTable,
                       LakehouseSilverTable, NotebookName, NotebookId, ManuallyEdited, ManualEditNote)
                  OUTPUT INSERTED.PipelineTableId
                  VALUES (@PipelineId, @TableId, @GroupSeq,
                          @Dms02LoadProc, @Dms02GetChangesProc, @LakehouseStagingTable, @LakehouseBronzeTable,
                          @LakehouseSilverTable, @NotebookName, @NotebookId, @ManuallyEdited, @ManualEditNote);", table);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_PipelineTable_Lakehouse]
                  SET TableId = @TableId, GroupSeq = @GroupSeq,
                      Dms02LoadProc = @Dms02LoadProc, Dms02GetChangesProc = @Dms02GetChangesProc,
                      LakehouseStagingTable = @LakehouseStagingTable, LakehouseBronzeTable = @LakehouseBronzeTable,
                      LakehouseSilverTable = @LakehouseSilverTable, NotebookName = @NotebookName, NotebookId = @NotebookId,
                      ManuallyEdited = @ManuallyEdited, ManualEditNote = @ManualEditNote
                  WHERE PipelineTableId = @PipelineTableId;", table);
        }
    }

    public async Task DeleteTableLakehouseAsync(int pipelineTableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_PipelineTable_Lakehouse] WHERE PipelineTableId = @pipelineTableId;", new { pipelineTableId });
    }

    // Stamps the Fabric notebook GUID onto EVERY membership row for a table, so the deploy targets the exact item by id
    // (never a name lookup, which can land on the wrong notebook). Called after the notebook is created/resolved on Publish.
    public async Task SetNotebookIdAsync(string tableName, string notebookId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync(
            @"UPDATE t SET NotebookId = @notebookId
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_ExcedeETLTable] e ON e.TableId = t.TableId
              WHERE e.TableName = @tableName;", new { tableName, notebookId });
    }

    // Sets/clears the manual-edit LOCK on EVERY membership row for a table (the notebook was hand-edited outside the tool,
    // so the generator must not overwrite it). Standalone + immediate — no full-row save, no publish, no regenerate.
    public async Task SetManualEditLockAsync(string tableName, bool locked, string? note)
    {
        await using var cn = Open();
        await cn.ExecuteAsync(
            @"UPDATE t SET ManuallyEdited = @locked, ManualEditNote = @note
              FROM dbo.[_PipelineTable_Lakehouse] t
              JOIN dbo.[_ExcedeETLTable] e ON e.TableId = t.TableId
              WHERE e.TableName = @tableName;", new { tableName, locked, note });
    }

    // ---- Per-table, per-stage run config (dbo._Stage / dbo._ExcedeETLTableStage) ----

    /// <summary>The dev/test/prod run config for a catalog table: one row per stage with the table's Enabled flag and load
    /// window (AllTime/FromDate) for that stage. Returns ALL stages (LEFT JOIN _Stage), defaulting to Enabled=1 / AllTime=0 /
    /// FromDate=NULL for a stage with no saved row yet (incl. an uncataloged table, tableId 0).</summary>
    public async Task<List<ExcedeTableStage>> GetTableStagesAsync(int tableId)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<ExcedeTableStage>(
            @"SELECT s.StageCode, s.StageName,
                     CAST(COALESCE(es.Enabled, 1) AS bit) AS Enabled,
                     CAST(COALESCE(es.AllTime, 0) AS bit) AS AllTime,
                     es.FromDate
              FROM dbo.[_Stage] s
              LEFT JOIN dbo.[_ExcedeETLTableStage] es ON es.StageCode = s.StageCode AND es.TableId = @tableId
              ORDER BY s.SortOrder;", new { tableId });
        return rows.ToList();
    }

    /// <summary>Upserts the per-stage run config for a table (one row per stage, keyed TableId + StageCode).</summary>
    public async Task SaveTableStagesAsync(int tableId, IEnumerable<ExcedeTableStage> stages)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var s in stages)
        {
            await cn.ExecuteAsync(
                @"MERGE dbo.[_ExcedeETLTableStage] AS tgt
                  USING (SELECT @tableId AS TableId, @StageCode AS StageCode) AS src
                     ON tgt.TableId = src.TableId AND tgt.StageCode = src.StageCode
                  WHEN MATCHED THEN
                      UPDATE SET Enabled = @Enabled, AllTime = @AllTime, FromDate = @FromDate, UpdatedUtc = SYSUTCDATETIME()
                  WHEN NOT MATCHED THEN
                      INSERT (TableId, StageCode, Enabled, AllTime, FromDate)
                      VALUES (@tableId, @StageCode, @Enabled, @AllTime, @FromDate);",
                new { tableId, s.StageCode, s.Enabled, s.AllTime, s.FromDate });
        }
    }

    /// <summary>Ensures a table has a run-config row for EVERY stage (default Enabled=1 / AllTime=0 / FromDate=NULL), so the
    /// pipeline's per-stage lookup finds it. Idempotent; called whenever a table is saved into a pipeline.</summary>
    private async Task EnsureTableStagesAsync(int tableId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync(
            @"INSERT INTO dbo.[_ExcedeETLTableStage] (TableId, StageCode, Enabled, AllTime, FromDate)
              SELECT @tableId, s.StageCode, 1, 0, NULL
              FROM dbo.[_Stage] s
              WHERE NOT EXISTS (SELECT 1 FROM dbo.[_ExcedeETLTableStage] es
                                WHERE es.TableId = @tableId AND es.StageCode = s.StageCode);",
            new { tableId });
    }

    /// <summary>The per-stage Fabric deployment targets (dbo._Stage): workspace + lakehouse/warehouse ids + warehouse
    /// endpoint for each stage. The promoted pipeline's Lookup joins _Stage on StageCode = @Stage so every table row carries
    /// that stage's targets and the Copy/Script connections resolve them via @item(). Returns all stages in SortOrder.</summary>
    public async Task<List<StageTarget>> GetStageTargetsAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<StageTarget>(
            @"SELECT StageCode, StageName, WorkspaceName, WorkspaceId, LakehouseId, WarehouseId, WarehouseEndpoint
              FROM dbo.[_Stage]
              ORDER BY SortOrder;");
        return rows.ToList();
    }

    /// <summary>Writes the per-stage Fabric targets back to dbo._Stage (one UPDATE per stage, keyed StageCode; only the
    /// target columns are touched, never StageName/SortOrder).</summary>
    public async Task SaveStageTargetsAsync(IEnumerable<StageTarget> stages)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var s in stages)
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_Stage]
                     SET WorkspaceName = @WorkspaceName, WorkspaceId = @WorkspaceId,
                         LakehouseId = @LakehouseId, WarehouseId = @WarehouseId, WarehouseEndpoint = @WarehouseEndpoint
                   WHERE StageCode = @StageCode;",
                new { s.WorkspaceName, s.WorkspaceId, s.LakehouseId, s.WarehouseId, s.WarehouseEndpoint, s.StageCode });
        }
    }

    /// <summary>Writes the per-stage notebook GUID for one table into dbo._ExcedeETLTableStage (keyed TableId + StageCode).
    /// Filled by the "Resolve notebook GUIDs" action, which looks the notebook up BY NAME in each stage's workspace — so the
    /// promoted pipeline runs that stage's own notebook (the deployment-pipeline copy), not Dev's.</summary>
    public async Task SetStageNotebookIdAsync(string tableName, string stageCode, string notebookId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync(
            @"UPDATE es
                 SET es.NotebookId = @notebookId
                FROM dbo.[_ExcedeETLTableStage] es
                JOIN dbo.[_ExcedeETLTable] e ON e.TableId = es.TableId
               WHERE e.TableName = @tableName AND es.StageCode = @stageCode;",
            new { tableName, stageCode, notebookId });
    }

    /// <summary>The RESOLVED Fabric notebook GUID per stage for a table (dbo._ExcedeETLTableStage.NotebookId, filled by
    /// "Resolve notebook GUIDs"), keyed by StageCode (case-insensitive). Stages with no resolved id are omitted.</summary>
    public async Task<Dictionary<string, string>> GetStageNotebookIdsAsync(int tableId)
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<StageNotebookRow>(
            "SELECT StageCode, NotebookId FROM dbo.[_ExcedeETLTableStage] WHERE TableId = @tableId;", new { tableId });
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (!string.IsNullOrWhiteSpace(r.StageCode) && !string.IsNullOrWhiteSpace(r.NotebookId))
            {
                map[r.StageCode] = r.NotebookId!;
            }
        }
        return map;
    }

    private sealed class StageNotebookRow
    {
        public string StageCode { get; set; } = "";
        public string? NotebookId { get; set; }
    }

    // ---- Column selection catalog (dbo._ExcedeETLTable / dbo._ExcedeETLColumn) ----

    /// <summary>The catalog TableId for a table name, or 0 if it has no catalog row yet.</summary>
    public async Task<int> GetExcedeTableIdAsync(string tableName)
    {
        await using var cn = Open();
        return await cn.ExecuteScalarAsync<int?>(
            "SELECT TableId FROM dbo.[_ExcedeETLTable] WHERE TableName = @tableName;", new { tableName }) ?? 0;
    }

    /// <summary>Gets the catalog TableId for a table, creating the catalog row if absent.</summary>
    public async Task<int> EnsureExcedeTableIdAsync(string tableName)
    {
        await using var cn = Open();
        var existing = await cn.ExecuteScalarAsync<int?>(
            "SELECT TableId FROM dbo.[_ExcedeETLTable] WHERE TableName = @tableName;", new { tableName });
        if (existing is int id)
        {
            return id;
        }

        // _ExcedeETLTable is now just the table catalog (TableId + TableName + CreatedUtc default). The DMS02 proc names
        // live on _PipelineTable_Lakehouse -- where the pipeline actually reads them -- so the catalog copy was redundant.
        return await cn.ExecuteScalarAsync<int>(
            @"INSERT INTO dbo.[_ExcedeETLTable] (TableName)
              OUTPUT INSERTED.TableId
              VALUES (@TableName);", new { TableName = tableName });
    }

    /// <summary>The persisted parent-date config for a catalog table (defaults when the catalog row doesn't exist yet).</summary>
    public async Task<ExcedeTableParentConfig> GetParentConfigAsync(string tableName)
    {
        await using var cn = Open();
        var cfg = await cn.QuerySingleOrDefaultAsync<ExcedeTableParentConfig>(
            @"SELECT UseParentDate, ParentTable, ChildKeyColumn, ParentKeyColumn, ParentWindowDateColumn,
                     DateColumn, Lookback, ClusterMode, ClusterPeriodDateColumn, GoldDropCreate
              FROM dbo.[_ExcedeETLTable] WHERE TableName = @tableName;", new { tableName });
        return cfg ?? new ExcedeTableParentConfig();
    }

    /// <summary>Upserts the parent-date config onto the catalog row (creates the catalog row first if the table isn't cataloged yet).</summary>
    public async Task SaveParentConfigAsync(string tableName, ExcedeTableParentConfig cfg)
    {
        await EnsureExcedeTableIdAsync(tableName);   // guarantee the _ExcedeETLTable row exists
        await using var cn = Open();
        await cn.ExecuteAsync(
            @"UPDATE dbo.[_ExcedeETLTable]
              SET UseParentDate           = @UseParentDate,
                  ParentTable             = @ParentTable,
                  ChildKeyColumn          = @ChildKeyColumn,
                  ParentKeyColumn         = @ParentKeyColumn,
                  ParentWindowDateColumn  = @ParentWindowDateColumn,
                  DateColumn              = @DateColumn,
                  Lookback                = @Lookback,
                  ClusterMode             = @ClusterMode,
                  ClusterPeriodDateColumn = @ClusterPeriodDateColumn
              WHERE TableName = @tableName;",
            new { tableName, cfg.UseParentDate, cfg.ParentTable, cfg.ChildKeyColumn, cfg.ParentKeyColumn, cfg.ParentWindowDateColumn, cfg.DateColumn, cfg.Lookback, cfg.ClusterMode, cfg.ClusterPeriodDateColumn });
    }

    /// <summary>Updates ONLY the gold-table build mode on the catalog row. Kept separate from <see cref="SaveParentConfigAsync"/>
    /// (which full-UPDATEs the parent/cluster columns) so those saves can never clobber this flag. Creates the catalog row first
    /// if the table isn't cataloged yet.</summary>
    public async Task SaveGoldDropCreateAsync(string tableName, bool goldDropCreate)
    {
        await EnsureExcedeTableIdAsync(tableName);
        await using var cn = Open();
        await cn.ExecuteAsync(
            "UPDATE dbo.[_ExcedeETLTable] SET GoldDropCreate = @goldDropCreate WHERE TableName = @tableName;",
            new { tableName, goldDropCreate });
    }

    /// <summary>Saved column inclusion choices for a catalog table (empty when tableId is 0 or none stored yet).</summary>
    public async Task<List<ExcedeColumnChoice>> GetColumnChoicesAsync(int tableId)
    {
        if (tableId == 0)
        {
            return new List<ExcedeColumnChoice>();
        }

        await using var cn = Open();
        var rows = await cn.QueryAsync<ExcedeColumnChoice>(
            @"SELECT ColumnName, Included, ExcludeNote, Ordinal
              FROM dbo.[_ExcedeETLColumn] WHERE TableId = @tableId;", new { tableId });
        return rows.ToList();
    }

    /// <summary>Upserts the column inclusion choices for a catalog table (one row per column, keyed TableId + ColumnName).</summary>
    public async Task SaveColumnChoicesAsync(int tableId, IEnumerable<ExcedeColumnChoice> choices)
    {
        await using var cn = Open();
        await cn.OpenAsync();
        foreach (var c in choices)
        {
            await cn.ExecuteAsync(
                @"MERGE dbo.[_ExcedeETLColumn] AS tgt
                  USING (SELECT @tableId AS TableId, @ColumnName AS ColumnName) AS src
                     ON tgt.TableId = src.TableId AND tgt.ColumnName = src.ColumnName
                  WHEN MATCHED THEN
                      UPDATE SET Included = @Included, ExcludeNote = @ExcludeNote, SourceType = @SqlType, Ordinal = @Ordinal
                  WHEN NOT MATCHED THEN
                      INSERT (TableId, ColumnName, Included, ExcludeNote, SourceType, Ordinal)
                      VALUES (@tableId, @ColumnName, @Included, @ExcludeNote, @SqlType, @Ordinal);",
                new { tableId, c.ColumnName, c.Included, c.ExcludeNote, c.SqlType, c.Ordinal });
        }
    }

    // ---- Column exclusion filters (dbo._ExcedeETLColumnFilter) ----

    /// <summary>The name-based column exclusion rules (each Expression is a case-insensitive regex), ordered by Expression.</summary>
    public async Task<List<ColumnFilterRule>> GetColumnFiltersAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<ColumnFilterRule>(
            "SELECT FilterId, Expression, Note, Enabled FROM dbo.[_ExcedeETLColumnFilter] ORDER BY Expression;");
        return rows.ToList();
    }

    /// <summary>Inserts (FilterId 0) or updates one exclusion rule.</summary>
    public async Task SaveColumnFilterAsync(ColumnFilterRule rule)
    {
        await using var cn = Open();
        if (rule.FilterId == 0)
        {
            rule.FilterId = await cn.ExecuteScalarAsync<int>(
                @"INSERT INTO dbo.[_ExcedeETLColumnFilter] (Expression, Note, Enabled)
                  OUTPUT INSERTED.FilterId
                  VALUES (@Expression, @Note, @Enabled);", rule);
        }
        else
        {
            await cn.ExecuteAsync(
                @"UPDATE dbo.[_ExcedeETLColumnFilter]
                  SET Expression = @Expression, Note = @Note, Enabled = @Enabled
                  WHERE FilterId = @FilterId;", rule);
        }
    }

    /// <summary>Deletes one exclusion rule.</summary>
    public async Task DeleteColumnFilterAsync(int filterId)
    {
        await using var cn = Open();
        await cn.ExecuteAsync("DELETE FROM dbo.[_ExcedeETLColumnFilter] WHERE FilterId = @filterId;", new { filterId });
    }

    // ---- Source introspection (bronze DB + Excede source DB, same server) ----

    /// <summary>User tables in the bronze DB dbo, excluding our underscore-prefixed control tables.</summary>
    public async Task<List<string>> GetBronzeTableNamesAsync()
    {
        await using var cn = Open();
        var rows = await cn.QueryAsync<string>(
            "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name NOT LIKE '[_]%' ORDER BY name;");
        return rows.ToList();
    }

    /// <summary>
    /// User tables in the Excede source database dbo, reached by three-part name over the same connection
    /// (ExcedeSchema is on the same server as bronze). Used to pick which Excede tables to bring into bronze.
    /// </summary>
    public async Task<List<string>> GetExcedeTableNamesAsync(string database)
    {
        await using var cn = Open();
        var sql = $@"SELECT TABLE_NAME
                     FROM {QuoteDatabase(database)}.INFORMATION_SCHEMA.TABLES
                     WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA = 'dbo'
                     ORDER BY TABLE_NAME;";
        var rows = await cn.QueryAsync<string>(sql);
        return rows.ToList();
    }

    /// <summary>Bracket-quotes a database identifier for safe use in a three-part name.</summary>
    private static string QuoteDatabase(string database) => "[" + database.Replace("]", "]]") + "]";

    /// <summary>
    /// Excede source table columns (name + base SQL type + nullability) in ordinal order, reached by three-part name.
    /// UDT aliases resolve to base types (so the bronze CREATE TABLE never depends on source UDTs); native types keep
    /// their declared length/precision.
    /// </summary>
    public async Task<List<BronzeColumn>> GetExcedeColumnsAsync(string database, string table)
    {
        await using var cn = Open();
        var sql = $@"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, DATETIME_PRECISION, IS_NULLABLE
                     FROM {QuoteDatabase(database)}.INFORMATION_SCHEMA.COLUMNS
                     WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = @table
                     ORDER BY ORDINAL_POSITION;";
        var rows = await cn.QueryAsync<ColumnRow>(sql, new { table });
        return rows.Select(r => new BronzeColumn(
                r.COLUMN_NAME,
                ResolveExcedeType(r),
                string.Equals(r.IS_NULLABLE, "YES", System.StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>Excede source primary-key column names in key order (empty if the table has no PK).</summary>
    public async Task<List<string>> GetExcedePrimaryKeyColumnsAsync(string database, string table)
    {
        await using var cn = Open();
        var db = QuoteDatabase(database);
        var sql = $@"SELECT kcu.COLUMN_NAME
                     FROM {db}.INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                     JOIN {db}.INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
                       ON tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
                      AND tc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
                     WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY'
                       AND tc.TABLE_SCHEMA = 'dbo' AND tc.TABLE_NAME = @table
                     ORDER BY kcu.ORDINAL_POSITION;";
        var rows = await cn.QueryAsync<string>(sql, new { table });
        return rows.ToList();
    }

    /// <summary>
    /// Declared foreign keys on an Excede source table, read from sys.foreign_keys over a three-part name. Each FK pairs
    /// this table's local column(s) with the referenced table's column(s) in key order. Excede declares few real FK
    /// constraints, so this is usually sparse -- the curated Schema Studio relationships fill the rest.
    /// </summary>
    public async Task<List<SilverForeignKey>> GetExcedeForeignKeysAsync(string database, string table)
    {
        await using var cn = Open();
        var db = QuoteDatabase(database);
        var sql = $@"SELECT fk.name            AS ForeignKeyName,
                            rt.name            AS ReferencedTable,
                            pc.name            AS LocalColumn,
                            rc.name            AS ReferencedColumn,
                            fkc.constraint_column_id AS Ordinal
                     FROM {db}.sys.foreign_keys fk
                     JOIN {db}.sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
                     JOIN {db}.sys.tables   pt ON pt.object_id = fk.parent_object_id
                     JOIN {db}.sys.schemas  ps ON ps.schema_id = pt.schema_id
                     JOIN {db}.sys.columns  pc ON pc.object_id = fk.parent_object_id AND pc.column_id = fkc.parent_column_id
                     JOIN {db}.sys.tables   rt ON rt.object_id = fk.referenced_object_id
                     JOIN {db}.sys.columns  rc ON rc.object_id = fk.referenced_object_id AND rc.column_id = fkc.referenced_column_id
                     WHERE ps.name = 'dbo' AND pt.name = @table
                     ORDER BY fk.name, fkc.constraint_column_id;";
        var rows = await cn.QueryAsync<ForeignKeyRow>(sql, new { table });
        return rows
            .GroupBy(r => r.ForeignKeyName)
            .Select(g => new SilverForeignKey(
                g.First().ReferencedTable,
                g.OrderBy(r => r.Ordinal)
                    .Select(r => (r.LocalColumn, r.ReferencedColumn))
                    .ToList()))
            .ToList();
    }

    // Resolve an Excede source column's declared type to a concrete base type for the bronze table. A UDT alias resolves
    // by name and carries its own length (t_text50 -> varchar(50)); a native type keeps its declared length/precision.
    private static string ResolveExcedeType(ColumnRow r)
    {
        var resolved = UdtTypeResolver.ResolveByName(r.DATA_TYPE);
        return string.Equals(resolved, r.DATA_TYPE, System.StringComparison.OrdinalIgnoreCase)
            ? FormatNativeType(r)
            : resolved;
    }

    private static string FormatNativeType(ColumnRow r)
    {
        var type = r.DATA_TYPE.ToLowerInvariant();
        switch (type)
        {
            case "varchar":
            case "char":
            case "nvarchar":
            case "nchar":
            case "binary":
            case "varbinary":
                var length = r.CHARACTER_MAXIMUM_LENGTH is null or -1
                    ? "max"
                    : r.CHARACTER_MAXIMUM_LENGTH.Value.ToString();
                return $"{type}({length})";
            case "decimal":
            case "numeric":
                return $"{type}({r.NUMERIC_PRECISION ?? 18}, {r.NUMERIC_SCALE ?? 0})";
            default:
                return type;
        }
    }

    private sealed class ColumnRow
    {
        public string COLUMN_NAME { get; set; } = "";
        public string DATA_TYPE { get; set; } = "";
        public int? CHARACTER_MAXIMUM_LENGTH { get; set; }
        public byte? NUMERIC_PRECISION { get; set; }
        public int? NUMERIC_SCALE { get; set; }
        public short? DATETIME_PRECISION { get; set; }
        public string IS_NULLABLE { get; set; } = "";
    }

    private sealed class ForeignKeyRow
    {
        public string ForeignKeyName { get; set; } = "";
        public string ReferencedTable { get; set; } = "";
        public string LocalColumn { get; set; } = "";
        public string ReferencedColumn { get; set; } = "";
        public int Ordinal { get; set; }
    }
}
