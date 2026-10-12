using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ExcedeDictionaryImporter.Configuration;

/// <summary>Single connection string (VVGBI_Integrations) for the Excede dictionary catalog, loaded from
/// appsettings.json with a per-user override layered on top so it can be set from the main window.</summary>
public sealed class AppSettings
{
    private const string IntegrationsName = "VVGBI_Integrations";

    public static AppSettings Current { get; private set; } = new AppSettings();

    public string IntegrationsConnectionString { get; private set; } = "";

    public bool HasIntegrationsConnection => !string.IsNullOrWhiteSpace(IntegrationsConnectionString);

    public static string UserSettingsPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExcedeDictionaryImporter",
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
            IntegrationsConnectionString = configuration.GetConnectionString(IntegrationsName) ?? ""
        };
    }

    public static void SaveConnectionString(string integrations)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);

        var root = new JsonObject
        {
            ["ConnectionStrings"] = new JsonObject
            {
                [IntegrationsName] = integrations ?? ""
            }
        };

        File.WriteAllText(UserSettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Load();
    }
}
