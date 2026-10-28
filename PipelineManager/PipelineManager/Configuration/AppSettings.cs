using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PipelineManager.Configuration;

/// <summary>
/// Connection configuration for PipelineManager. Holds the connection strings -- VVG_Bronze (control
/// tables + bronze data/procs, on-prem), Bronze_FabricSqlDbConnection (the Fabric SQL Database: bronze +
/// silver target), GoldWarehouseConnection (the Fabric Warehouse for the future gold hop), and
/// SchemaStudioConnection. They load from -- and the Settings window saves back to -- appsettings.json in the
/// app's base directory (bin). No per-user override.
/// </summary>
public sealed class AppSettings
{
    private const string BronzeName = "VVG_Bronze";
    private const string FabricSqlDbName = "Bronze_FabricSqlDbConnection";
    private const string GoldWarehouseName = "GoldWarehouseConnection";
    private const string SchemaStudioName = "SchemaStudioConnection";

    /// <summary>Default local path for the generated-SQL git repository when none is configured.</summary>
    private const string DefaultSqlRepoFolder = @"C:\VSCodeProjects\VVG_PipelinesSQL";

    public static AppSettings Current { get; private set; } = new AppSettings();

    /// <summary>VVG_Bronze (on-prem / Azure SQL MI) -- the control tables and the bronze data/procs.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>Bronze_FabricSqlDbConnection (Fabric SQL Database) -- the SQL-DB bronze + silver target.</summary>
    public string FabricSqlDbConnectionString { get; private set; } = "";

    /// <summary>GoldWarehouseConnection (Fabric Warehouse, VVG_Gold_Warehouse) -- the future gold hop (table + merge). Not yet consumed.</summary>
    public string GoldWarehouseConnectionString { get; private set; } = "";

    /// <summary>SchemaStudioConnection (Database=SchemaStudio) -- the relationship store (DatabaseRelationships + dbo.Databases) for FK surrogate keys.</summary>
    public string SchemaStudioConnectionString { get; private set; } = "";

    /// <summary>Catalogs:FabricSqlDb -- the Fabric SQL DB catalog NAME (no GUID) used to build 3-part names in generated SQL.</summary>
    public string FabricSqlDbCatalog { get; private set; } = "Bronze_Source_System_SQLDB";

    /// <summary>Catalogs:GoldWarehouse -- the gold Fabric Warehouse catalog NAME used in the (future) gold merge generation.</summary>
    public string GoldWarehouseCatalog { get; private set; } = "VVG_Gold_Warehouse";

    /// <summary>SqlRepoFolder -- local working-tree folder of the git repo that holds each table's generated SQL (committed on Apply).</summary>
    public string SqlRepoFolder { get; private set; } = DefaultSqlRepoFolder;

    public bool HasSqlRepoFolder => !string.IsNullOrWhiteSpace(SqlRepoFolder);

    public bool HasConnection => !string.IsNullOrWhiteSpace(ConnectionString);
    public bool HasFabricSqlDbConnection => !string.IsNullOrWhiteSpace(FabricSqlDbConnectionString);
    public bool HasGoldWarehouseConnection => !string.IsNullOrWhiteSpace(GoldWarehouseConnectionString);
    public bool HasSchemaStudioConnection => !string.IsNullOrWhiteSpace(SchemaStudioConnectionString);

    /// <summary>The single config file the app reads and writes: appsettings.json in the base directory (bin).</summary>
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
            FabricSqlDbConnectionString = configuration.GetConnectionString(FabricSqlDbName) ?? "",
            GoldWarehouseConnectionString = configuration.GetConnectionString(GoldWarehouseName) ?? "",
            SchemaStudioConnectionString = configuration.GetConnectionString(SchemaStudioName) ?? "",
            FabricSqlDbCatalog = configuration["Catalogs:FabricSqlDb"] is { Length: > 0 } fsqlCat ? fsqlCat : "Bronze_Source_System_SQLDB",
            GoldWarehouseCatalog = configuration["Catalogs:GoldWarehouse"] is { Length: > 0 } goldCat ? goldCat : "VVG_Gold_Warehouse",
            SqlRepoFolder = configuration["SqlRepoFolder"] is { Length: > 0 } repoFolder ? repoFolder : DefaultSqlRepoFolder
        };
    }

    /// <summary>Persists all connection strings + catalogs + the SQL repo folder to appsettings.json in the base directory (bin), then reloads Current.</summary>
    public static void SaveConnectionStrings(string bronze, string fabricSqlDb, string goldWarehouse, string schemaStudio, string fabricSqlDbCatalog, string goldWarehouseCatalog, string sqlRepoFolder)
    {
        var root = new JsonObject
        {
            ["ConnectionStrings"] = new JsonObject
            {
                [BronzeName] = bronze ?? "",
                [FabricSqlDbName] = fabricSqlDb ?? "",
                [GoldWarehouseName] = goldWarehouse ?? "",
                [SchemaStudioName] = schemaStudio ?? ""
            },
            ["Catalogs"] = new JsonObject
            {
                ["FabricSqlDb"] = fabricSqlDbCatalog ?? "",
                ["GoldWarehouse"] = goldWarehouseCatalog ?? ""
            },
            ["SqlRepoFolder"] = sqlRepoFolder ?? ""
        };

        File.WriteAllText(SettingsFilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }
}
