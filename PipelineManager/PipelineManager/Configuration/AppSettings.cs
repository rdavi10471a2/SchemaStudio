using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PipelineManager.Configuration;

/// <summary>
/// Connection configuration for PipelineManager. Holds two connection strings -- VVG_Bronze (control
/// tables + bronze data/procs, on-prem) and Bronze_WarehouseConnection (the Fabric Warehouse: staging/dbo
/// tables + merge proc). Both load from appsettings.json with a per-user override file layered on top, so
/// they can be set from the Settings window.
/// </summary>
public sealed class AppSettings
{
    private const string BronzeName = "VVG_Bronze";
    private const string WarehouseName = "Bronze_WarehouseConnection";

    public static AppSettings Current { get; private set; } = new AppSettings();

    /// <summary>VVG_Bronze (on-prem / Azure SQL MI) -- the control tables and the bronze data/procs.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>Bronze_WarehouseConnection (Fabric Warehouse) -- the staging/dbo tables and the merge proc.</summary>
    public string WarehouseConnectionString { get; private set; } = "";

    public bool HasConnection => !string.IsNullOrWhiteSpace(ConnectionString);
    public bool HasWarehouseConnection => !string.IsNullOrWhiteSpace(WarehouseConnectionString);

    /// <summary>Per-user override: %LOCALAPPDATA%\PipelineManager\appsettings.user.json.</summary>
    public static string UserSettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PipelineManager",
        "appsettings.user.json");

    public static void Load()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile(UserSettingsPath, optional: true, reloadOnChange: false)
            .Build();

        Current = new AppSettings
        {
            ConnectionString = configuration.GetConnectionString(BronzeName) ?? "",
            WarehouseConnectionString = configuration.GetConnectionString(WarehouseName) ?? ""
        };
    }

    /// <summary>Persists both connection strings to the per-user override file, then reloads Current.</summary>
    public static void SaveConnectionStrings(string bronze, string warehouse)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);

        var root = new JsonObject
        {
            ["ConnectionStrings"] = new JsonObject
            {
                [BronzeName] = bronze ?? "",
                [WarehouseName] = warehouse ?? ""
            }
        };

        File.WriteAllText(UserSettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }
}
