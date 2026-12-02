using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PipelineManagerV2.Configuration;

/// <summary>
/// Connection configuration for PipelineManagerV2 (lakehouse-only). Holds the connection strings -- VVG_Bronze (control
/// tables + the DMS02 bronze source, on-prem / Azure SQL MI), SchemaStudio (the Excede dictionary catalog + curated FK
/// relationships), and the gold Fabric Warehouse -- the Excede SOURCE database name, plus the Fabric lakehouse name/GUID
/// bound as the generated notebook's default lakehouse. Loads from, and saves back to, appsettings.json.
/// </summary>
public sealed class AppSettings
{
    private const string BronzeName = "VVG_Bronze";
    private const string SchemaStudioName = "SchemaStudioConnection";
    private const string GoldWarehouseName = "GoldWarehouseConnection";
    private const string DefaultRepoFolder = @"C:\VSCodeProjects\VVG_PipelineOutputs";

    public static AppSettings Current { get; private set; } = new AppSettings();

    /// <summary>VVG_Bronze (on-prem / Azure SQL MI) -- the control tables and the DMS02 bronze source procs.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>SchemaStudio (Database=SchemaStudio) -- the Excede dictionary catalog + DatabaseRelationships store.</summary>
    public string SchemaStudioConnectionString { get; private set; } = "";

    /// <summary>GoldWarehouseConnection (Fabric Warehouse) -- target for the gold staging/table/merge-proc Apply.</summary>
    public string GoldWarehouseConnectionString { get; private set; } = "";

    /// <summary>GoldWarehouse:Name -- the Fabric Warehouse NAME (Initial Catalog) kept as a single editable variable rather
    /// than buried in the connection string. Injected into the gold connection at use time (GoldWarehouseConnectionResolved)
    /// and reusable as a plain name for generated SQL / semantic-model TMDL / per-environment CI-CD. Blank = use the
    /// connection string's own catalog.</summary>
    public string GoldWarehouseCatalog { get; private set; } = "";

    /// <summary>The gold warehouse connection with Initial Catalog set from <see cref="GoldWarehouseCatalog"/> (when set) --
    /// so pointing at a different warehouse is a one-field change, not a connection-string rewrite. Open the gold connection
    /// with this; falls back to the raw string when the name is blank or the string can't be parsed.</summary>
    public string GoldWarehouseConnectionResolved
    {
        get
        {
            if (string.IsNullOrWhiteSpace(GoldWarehouseConnectionString) || string.IsNullOrWhiteSpace(GoldWarehouseCatalog))
            {
                return GoldWarehouseConnectionString;
            }
            try
            {
                return new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(GoldWarehouseConnectionString)
                {
                    InitialCatalog = GoldWarehouseCatalog
                }.ConnectionString;
            }
            catch
            {
                return GoldWarehouseConnectionString;
            }
        }
    }

    /// <summary>ExcedeDatabase -- the Excede SOURCE database (same server as VVG_Bronze) introspected for tables/columns/FKs.</summary>
    public string ExcedeDatabase { get; private set; } = "ExcedeSchema";

    /// <summary>Lakehouse:Name -- the Fabric lakehouse NAME bound as the generated notebook's default lakehouse.</summary>
    public string LakehouseName { get; private set; } = "Bronze_Source_System_Lakehouse";

    /// <summary>Lakehouse:Id -- the Fabric lakehouse artifact GUID for the default-lakehouse binding.</summary>
    public string LakehouseId { get; private set; } = "";

    /// <summary>RepoFolder -- local git working tree that holds ALL generated code under source control (DMS02 SQL, gold
    /// warehouse SQL, and the lakehouse notebook .ipynb). A notebook's prior .ipynb is committed here before an overwrite
    /// so a change can be rolled back. Edited in the Source Control settings screen; preserved across other Settings saves.</summary>
    public string RepoFolder { get; private set; } = DefaultRepoFolder;

    public bool HasRepoFolder => !string.IsNullOrWhiteSpace(RepoFolder);

    /// <summary>When true, switching the selected table prompts before clearing the generated code (notebook + DMS02 +
    /// warehouse tabs) so the prior table's SQL can't be applied against the new one. Opt-out toggle in the Settings window.</summary>
    public bool ConfirmClearGeneratedOnSwitch { get; private set; } = true;

    /// <summary>Fabric:WorkspaceId -- the Fabric workspace GUID that holds the generated notebooks (auto check/create + deploy target).</summary>
    public string FabricWorkspaceId { get; private set; } = "6fd3b275-5005-4f7a-ad1e-2ced0e2fd142";

    /// <summary>Fabric:ClientId -- public app id for the INTERACTIVE Fabric sign-in. Defaults to the Azure PowerShell first-party
    /// app, which is pre-consented in most tenants and can mint api.fabric.microsoft.com tokens. Override only if that app is blocked.</summary>
    public string FabricClientId { get; private set; } = "1950a258-227b-4e31-a9cf-717495945fc2";

    /// <summary>Fabric:TenantId -- optional tenant GUID for the interactive sign-in (blank = the credential's home tenant).</summary>
    public string FabricTenantId { get; private set; } = "";

    public bool HasConnection => !string.IsNullOrWhiteSpace(ConnectionString);
    public bool HasSchemaStudioConnection => !string.IsNullOrWhiteSpace(SchemaStudioConnectionString);
    public bool HasGoldWarehouseConnection => !string.IsNullOrWhiteSpace(GoldWarehouseConnectionString);

    private static string SettingsFilePath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public static void Load()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        Current = new AppSettings
        {
            ConnectionString = configuration.GetConnectionString(BronzeName) ?? "",
            SchemaStudioConnectionString = configuration.GetConnectionString(SchemaStudioName) ?? "",
            GoldWarehouseConnectionString = configuration.GetConnectionString(GoldWarehouseName) ?? "",
            GoldWarehouseCatalog = configuration["GoldWarehouse:Name"] ?? "",
            ExcedeDatabase = configuration["ExcedeDatabase"] is { Length: > 0 } ex ? ex : "ExcedeSchema",
            LakehouseName = configuration["Lakehouse:Name"] is { Length: > 0 } lhName ? lhName : "Bronze_Source_System_Lakehouse",
            LakehouseId = configuration["Lakehouse:Id"] ?? "",
            RepoFolder = configuration["RepoFolder"] is { Length: > 0 } repoFolder ? repoFolder : DefaultRepoFolder,
            ConfirmClearGeneratedOnSwitch = !bool.TryParse(configuration["ConfirmClearGeneratedOnSwitch"], out var confirmClear) || confirmClear,
            FabricWorkspaceId = configuration["Fabric:WorkspaceId"] is { Length: > 0 } fw ? fw : "6fd3b275-5005-4f7a-ad1e-2ced0e2fd142",
            FabricClientId = configuration["Fabric:ClientId"] is { Length: > 0 } fc ? fc : "1950a258-227b-4e31-a9cf-717495945fc2",
            FabricTenantId = configuration["Fabric:TenantId"] ?? ""
        };
    }

    /// <summary>Persists the connection strings (incl. the gold warehouse), the Excede database, and the lakehouse binding
    /// to appsettings.json (bin), then reloads Current.</summary>
    public static void Save(string bronze, string schemaStudio, string goldWarehouse, string goldWarehouseCatalog, string excedeDatabase, string lakehouseName, string lakehouseId, bool confirmClearGeneratedOnSwitch, string fabricWorkspaceId, string fabricClientId, string fabricTenantId, string repoFolder)
    {
        var root = new JsonObject
        {
            ["ConnectionStrings"] = new JsonObject
            {
                [BronzeName] = bronze ?? "",
                [SchemaStudioName] = schemaStudio ?? "",
                [GoldWarehouseName] = goldWarehouse ?? ""
            },
            ["ExcedeDatabase"] = string.IsNullOrWhiteSpace(excedeDatabase) ? "ExcedeSchema" : excedeDatabase,
            ["RepoFolder"] = string.IsNullOrWhiteSpace(repoFolder) ? DefaultRepoFolder : repoFolder,
            ["GoldWarehouse"] = new JsonObject { ["Name"] = goldWarehouseCatalog ?? "" },
            ["Lakehouse"] = new JsonObject
            {
                ["Name"] = lakehouseName ?? "",
                ["Id"] = lakehouseId ?? ""
            },
            ["ConfirmClearGeneratedOnSwitch"] = confirmClearGeneratedOnSwitch,
            ["Fabric"] = new JsonObject
            {
                ["WorkspaceId"] = string.IsNullOrWhiteSpace(fabricWorkspaceId) ? "6fd3b275-5005-4f7a-ad1e-2ced0e2fd142" : fabricWorkspaceId,
                ["ClientId"] = string.IsNullOrWhiteSpace(fabricClientId) ? "1950a258-227b-4e31-a9cf-717495945fc2" : fabricClientId,
                ["TenantId"] = fabricTenantId ?? ""
            }
        };

        File.WriteAllText(SettingsFilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }

    /// <summary>Updates ONLY the source-control repo folder in appsettings.json (read-modify-write, so every other setting
    /// is preserved), then reloads Current. Used by the dedicated Source Control settings screen.</summary>
    public static void SaveRepoFolder(string repoFolder)
    {
        JsonObject root;
        try { root = JsonNode.Parse(File.ReadAllText(SettingsFilePath)) as JsonObject ?? new JsonObject(); }
        catch { root = new JsonObject(); }
        root["RepoFolder"] = repoFolder ?? "";
        File.WriteAllText(SettingsFilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }
}
