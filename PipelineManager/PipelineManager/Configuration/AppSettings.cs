using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PipelineManager.Configuration;

/// <summary>
/// Connection configuration for PipelineManager. Holds two connection strings -- VVG_Silver (control
/// tables + on-prem procs) and VVG_SilverSQL (Fabric SQL Database). Both load from appsettings.json with
/// a per-user override file layered on top, so they can be set from the Settings window.
/// </summary>
public sealed class AppSettings
{
    private const string SilverName = "VVG_Silver";
    private const string SilverSqlName = "VVG_SilverSQL";

    public static AppSettings Current { get; private set; } = new AppSettings();

    /// <summary>VVG_Silver (on-prem / Azure SQL MI) -- the control tables and the on-prem procs.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>VVG_SilverSQL (Fabric SQL Database) -- the staging/dbo tables and the merge proc.</summary>
    public string SilverSqlConnectionString { get; private set; } = "";

    public bool HasConnection => !string.IsNullOrWhiteSpace(ConnectionString);
    public bool HasSilverSqlConnection => !string.IsNullOrWhiteSpace(SilverSqlConnectionString);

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
            ConnectionString = configuration.GetConnectionString(SilverName) ?? "",
            SilverSqlConnectionString = configuration.GetConnectionString(SilverSqlName) ?? ""
        };
    }

    /// <summary>Persists both connection strings to the per-user override file, then reloads Current.</summary>
    public static void SaveConnectionStrings(string silver, string silverSql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);

        var root = new JsonObject
        {
            ["ConnectionStrings"] = new JsonObject
            {
                [SilverName] = silver ?? "",
                [SilverSqlName] = silverSql ?? ""
            }
        };

        File.WriteAllText(UserSettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }
}
