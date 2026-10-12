using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Radzen;
using SchemaStudio.Data.Models;
using SchemaStudio.Data.Repositories;
using SchemaStudioWebViewer.Data;

namespace SchemaStudioWebViewer.Components.Pages.BaseViewCreator;

/// <summary>
/// Saves the current Base View Creator projection to Schema Studio as a raw base object: a SchemaObject
/// header plus one SchemaObjectColumn per projection output column. No deployed view is required -- the
/// columns come from the in-memory projection, and business metadata comes from the Excede dictionary
/// catalog (the view SQL no longer carries @Business* comments).
/// </summary>
public partial class BaseViewCreator
{
    [Inject] private SchemaObjectColumnRepository SchemaObjectColumnRepository { get; set; } = default!;
    [Inject] private DatabaseDomainRepository DatabaseDomainRepository { get; set; } = default!;
    [Inject] private ExcedeCatalogRepository ExcedeCatalogRepository { get; set; } = default!;

    // Conformed control-column defaults, mirrored from BuildControlProjectionLines (Sql.cs 532-546).
    private const string SourceDbBusinessName = "Source DB";
    private const string SourceDbBusinessDescription = "Name of the source Database the row originated from.";
    private const string TableNameBusinessName = "Source Table Name";
    private const string TableNameBusinessDescription = "Name of the source Table the row originated from.";

    private bool SchemaStudioSaving { get => State.SchemaStudioSaving; set => State.SchemaStudioSaving = value; }
    private string SsBusinessName { get => State.SsBusinessName; set => State.SsBusinessName = value; }
    private string SsDomain { get => State.SsDomain; set => State.SsDomain = value; }
    private string SsBusinessDescription { get => State.SsBusinessDescription; set => State.SsBusinessDescription = value; }
    private string SsDeveloperNotes { get => State.SsDeveloperNotes; set => State.SsDeveloperNotes = value; }
    private List<string> SsDomainOptions => State.SsDomainOptions;
    private bool SsIsBaseObject { get => State.SsIsBaseObject; set => State.SsIsBaseObject = value; }

    private bool CanSaveToSchemaStudio =>
        !SchemaStudioSaving &&
        Columns.Count > 0 &&
        !string.IsNullOrWhiteSpace(SelectedTableName) &&
        !string.IsNullOrWhiteSpace(SelectedDatabaseName);

    private DatabaseDefinition? SelectedSourceDatabase =>
        Databases.FirstOrDefault(database =>
            string.Equals(database.DatabaseName, SelectedDatabaseName, StringComparison.OrdinalIgnoreCase));

    private async Task OpenSchemaStudioTabAsync()
    {
        await SetWorkspaceTab("schemastudio");
        await LoadSchemaStudioContextAsync();
    }

    private async Task LoadSchemaStudioContextAsync()
    {
        var database = SelectedSourceDatabase;
        if (database is null || database.DatabaseId == 0)
        {
            State.SsDomainOptions = new List<string> { DatabaseDomainRepository.UnknownDomainName };
            if (string.IsNullOrWhiteSpace(SsDomain))
            {
                SsDomain = DatabaseDomainRepository.UnknownDomainName;
            }
            return;
        }

        try
        {
            var domains = (await DatabaseDomainRepository.GetByDatabaseIdAsync(database.DatabaseId))
                .Select(domain => domain.Domain)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToList();
            if (!domains.Any(name => string.Equals(name, DatabaseDomainRepository.UnknownDomainName, StringComparison.OrdinalIgnoreCase)))
            {
                domains.Insert(0, DatabaseDomainRepository.UnknownDomainName);
            }
            State.SsDomainOptions = domains;
        }
        catch (Exception ex)
        {
            State.SsDomainOptions = new List<string> { DatabaseDomainRepository.UnknownDomainName };
            NotificationService.Notify(NotificationSeverity.Warning, "Domains unavailable", ex.Message, 5000);
        }

        if (string.IsNullOrWhiteSpace(SsDomain))
        {
            SsDomain = DatabaseDomainRepository.UnknownDomainName;
        }

        if (string.IsNullOrWhiteSpace(SsBusinessName) || string.IsNullOrWhiteSpace(SsBusinessDescription))
        {
            var table = await SafeGetCatalogTableAsync(SelectedTableName);
            if (string.IsNullOrWhiteSpace(SsBusinessName))
            {
                SsBusinessName = BuildSchemaStudioBusinessName(table?.BusinessName);
            }
            if (string.IsNullOrWhiteSpace(SsBusinessDescription) && table is not null)
            {
                SsBusinessDescription = table.Description ?? "";
            }
        }
    }

    // Default header business name: the physical table name with the catalog's English name in parentheses
    // (e.g. "ACBNK (Account Bank)"), or just the table name when the catalog has no English name for it.
    private string BuildSchemaStudioBusinessName(string? englishName) =>
        string.IsNullOrWhiteSpace(englishName)
            ? SelectedTableName
            : $"{SelectedTableName} ({englishName.Trim()})";

    // Clears the Schema Studio header so loading a different source table re-derives it instead of
    // leaving the previously-loaded table's business name / description / domain in the tab.
    private void ResetSchemaStudioContext()
    {
        State.SsExistingSchemaObjectId = 0;
        SsBusinessName = "";
        SsBusinessDescription = "";
        SsDeveloperNotes = "";
        SsDomain = "";
        SsIsBaseObject = true;
        State.SsDomainOptions = new List<string>();
    }

    private async Task SaveToSchemaStudioAsync()
    {
        if (SchemaStudioSaving)
        {
            return;
        }

        if (Columns.Count == 0 || string.IsNullOrWhiteSpace(SelectedTableName))
        {
            NotificationService.Notify(NotificationSeverity.Info, "Load a table first",
                "Select and load a source table before saving to Schema Studio.", 4000);
            return;
        }

        if (string.IsNullOrWhiteSpace(SsBusinessName))
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Business Name required",
                "Enter a Business Name before saving to Schema Studio.", 4000);
            return;
        }

        if (string.IsNullOrWhiteSpace(SsDomain))
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Domain required",
                "Select a Domain before saving to Schema Studio.", 4000);
            return;
        }

        var database = SelectedSourceDatabase;
        if (database is null || database.DatabaseId == 0)
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Unknown source database",
                "Could not resolve the selected source database registration.", 5000);
            return;
        }

        SchemaStudioSaving = true;
        try
        {
            var columns = await BuildSchemaStudioColumnsAsync(database.DatabaseName);
            if (columns.Count == 0)
            {
                NotificationService.Notify(NotificationSeverity.Warning, "No columns to save",
                    "The current projection produced no output columns.", 5000);
                return;
            }

            var existing = await SchemaObjectRepository.GetBaseObjectBySourceTableAsync(database.DatabaseId, SelectedTableName);

            var header = existing ?? new SchemaObjectDefinition();
            header.DatabaseId = database.DatabaseId;
            header.SourceDatabaseName = TargetDatabaseName;
            header.SourceSchemaName = string.IsNullOrWhiteSpace(TargetSchemaName) ? "dbo" : TargetSchemaName;
            header.SourceObjectName = string.IsNullOrWhiteSpace(TargetViewName) ? SelectedTableName : TargetViewName;
            header.SourceTableName = SelectedTableName;
            header.IsBaseObject = SsIsBaseObject;
            header.Domain = SsDomain.Trim();
            header.BusinessName = SsBusinessName.Trim();
            header.BusinessDescription = SsNullIfBlank(SsBusinessDescription);
            header.DeveloperNotes = SsNullIfBlank(SsDeveloperNotes);
            header.IsActive = true;

            int schemaObjectId;
            if (existing is null)
            {
                schemaObjectId = await SchemaObjectRepository.CreateAsync(header);
            }
            else
            {
                schemaObjectId = existing.SchemaObjectId;
                header.SchemaObjectId = schemaObjectId;
                await SchemaObjectRepository.UpdateAsync(header);
            }

            State.SsExistingSchemaObjectId = schemaObjectId;

            var existingColumnsByName = (schemaObjectId == 0
                    ? Array.Empty<SchemaObjectColumnDefinition>()
                    : (await SchemaObjectColumnRepository.GetByObjectAsync(schemaObjectId)).ToArray())
                .Where(column => !string.IsNullOrWhiteSpace(column.SourceColumnName))
                .GroupBy(column => column.SourceColumnName!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var column in columns)
            {
                column.SchemaObjectId = schemaObjectId;
                if (existingColumnsByName.TryGetValue(column.SourceColumnName ?? "", out var prior))
                {
                    column.SchemaObjectColumnId = prior.SchemaObjectColumnId;
                    column.BusinessName = SsFirstNonBlank(prior.BusinessName, column.BusinessName);
                    column.BusinessDescription = SsFirstNonBlank(prior.BusinessDescription, column.BusinessDescription);
                    column.DeveloperNotes = prior.DeveloperNotes;
                }
            }

            await SchemaObjectColumnRepository.SaveFullSnapshotAsync(columns);

            NotificationService.Notify(NotificationSeverity.Success,
                existing is null ? "Base object created in Schema Studio" : "Base object updated in Schema Studio",
                $"'{SsBusinessName.Trim()}' and {columns.Count} column(s) were saved.", 5000);
        }
        catch (Exception ex)
        {
            NotificationService.Notify(NotificationSeverity.Error, "Save to Schema Studio failed", ex.Message, 8000);
        }
        finally
        {
            SchemaStudioSaving = false;
        }
    }

    private async Task<List<SchemaObjectColumnDefinition>> BuildSchemaStudioColumnsAsync(string sourceDatabaseName)
    {
        var schemaName = string.IsNullOrWhiteSpace(SelectedSchemaName) ? "dbo" : SelectedSchemaName;
        var catalogByColumn = (await SafeGetCatalogColumnsAsync(SelectedTableName))
            .GroupBy(column => column.ColumnName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var columns = new List<SchemaObjectColumnDefinition>();
        var ordinal = 0;

        void Add(string outputName, string? baseColumnName, string? businessName, string? businessDescription)
        {
            ordinal++;
            columns.Add(new SchemaObjectColumnDefinition
            {
                OrdinalPosition = ordinal,
                SourceColumnName = outputName,
                BaseDatabaseName = sourceDatabaseName,
                BaseSchemaName = schemaName,
                BaseObjectName = SelectedTableName,
                BaseColumnName = baseColumnName,
                IsBaseDefinition = true,
                BusinessName = businessName,
                BusinessDescription = businessDescription
            });
        }

        Add(SourceDbColumnName, null, SourceDbBusinessName, SourceDbBusinessDescription);
        Add(TableNameColumnName, null, TableNameBusinessName, TableNameBusinessDescription);

        foreach (var projection in BuildProjectionSpecs())
        {
            catalogByColumn.TryGetValue(projection.OutputColumnName, out var catalog);
            var businessName = SsFirstNonBlank(projection.BusinessName, catalog?.BusinessName);
            var businessDescription = SsFirstNonBlank(projection.BusinessDescription, catalog?.Description);
            Add(projection.OutputColumnName, projection.OutputColumnName, businessName, businessDescription);
        }

        return columns;
    }

    private async Task<IReadOnlyList<ExcedeCatalogRepository.ExcedeColumnMetadata>> SafeGetCatalogColumnsAsync(string tableName)
    {
        try
        {
            return await ExcedeCatalogRepository.GetColumnsAsync(tableName);
        }
        catch
        {
            return Array.Empty<ExcedeCatalogRepository.ExcedeColumnMetadata>();
        }
    }

    private async Task<ExcedeCatalogRepository.ExcedeTableMetadata?> SafeGetCatalogTableAsync(string tableName)
    {
        try
        {
            return await ExcedeCatalogRepository.GetTableAsync(tableName);
        }
        catch
        {
            return null;
        }
    }

    private static string? SsNullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? SsFirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
