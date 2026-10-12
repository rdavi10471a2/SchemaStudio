using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Radzen;
using SchemaStudio.Data.Models;
using SchemaStudio.Data.Repositories;
using SchemaStudioWebViewer.Data;

namespace SchemaStudioWebViewer.Components.Pages.ManageViewsNext;

public partial class ManageViewsNext
{
    [Inject] private TableSchemaSmoRepository TableSchemaSmoRepository { get; set; } = default!;
    [Inject] private ExcedeCatalogRepository ExcedeCatalogRepository { get; set; } = default!;

    /// <summary>
    /// Gates the "Fill from Excede" action: a base object whose source is an Excede database. The catalog
    /// lookup itself is keyed by Table.Column (install-independent); the DB-name check just decides whether
    /// to offer the button for this source.
    /// </summary>
    private bool CanFillFromExcede =>
        EditableObject is { IsBaseObject: true } &&
        !string.IsNullOrWhiteSpace(EditableObject.SourceTableName) &&
        SelectedDatabase?.DatabaseName is { } db &&
        db.Contains("Excede", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the raw column list straight from the source table (SMO) and refreshes business metadata from the
    /// Excede dictionary catalog, keyed by Table.Column. No view parse, no comment-binding. The catalog is the
    /// source of truth for base objects, so a catalog value OVERWRITES the saved name/description (falling back
    /// to the existing value only when the catalog is blank). Curation is protected upstream in the catalog via
    /// its IsCurated flag (the importer leaves curated rows untouched on re-import); DisableInheritance is a
    /// lookup/derived-view concern and has no meaning here. Column ids and Developer Notes are preserved; new
    /// source columns are added, dropped columns fall off. The user reviews and then Saves.
    /// </summary>
    private async Task FillFromExcedeAsync()
    {
        if (EditableObject == null || string.IsNullOrWhiteSpace(EditableObject.SourceTableName))
        {
            return;
        }

        var databaseName = SelectedDatabase?.DatabaseName;
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Source database missing",
                "No source database is selected to read columns from.", 5000);
            return;
        }

        var schemaName = string.IsNullOrWhiteSpace(EditableObject.SourceSchemaName) ? "dbo" : EditableObject.SourceSchemaName!;
        var tableName = EditableObject.SourceTableName!;

        await EnterBusyAsync();
        try
        {
            if (!await ExcedeCatalogRepository.CatalogExistsAsync())
            {
                NotificationService.Notify(NotificationSeverity.Warning, "Excede catalog not found",
                    $"The dictionary catalog isn't deployed in {ExcedeCatalogRepository.CatalogDatabase} yet -- run the Excede Dictionary Importer first. Loading raw columns without business metadata.", 7000);
            }

            var details = await TableSchemaSmoRepository.GetTableDetailsAsync(databaseName, schemaName, tableName);

            var catalogByColumn = (await SafeGetCatalogColumnsAsync(tableName))
                .GroupBy(column => column.ColumnName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            var existingByName = SavedColumns
                .Where(column => !string.IsNullOrWhiteSpace(column.SourceColumnName))
                .GroupBy(column => column.SourceColumnName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            var rebuilt = new List<SchemaObjectColumnDefinition>();
            var ordinal = 0;
            foreach (var column in details.Columns)
            {
                ordinal++;
                existingByName.TryGetValue(column.ColumnName, out var existing);
                catalogByColumn.TryGetValue(column.ColumnName, out var catalog);

                rebuilt.Add(new SchemaObjectColumnDefinition
                {
                    SchemaObjectColumnId = existing?.SchemaObjectColumnId ?? 0,
                    SchemaObjectId = EditableObject.SchemaObjectId,
                    OrdinalPosition = ordinal,
                    SourceColumnName = column.ColumnName,
                    BaseDatabaseName = databaseName,
                    BaseSchemaName = schemaName,
                    BaseObjectName = tableName,
                    BaseColumnName = column.ColumnName,
                    IsBaseDefinition = true,
                    // Catalog is the source of truth for base objects: its value overwrites the saved
                    // name/description, falling back to the existing value only when the catalog is blank.
                    BusinessName = FirstNonBlank(catalog?.BusinessName, existing?.BusinessName),
                    BusinessDescription = FirstNonBlank(catalog?.Description, existing?.BusinessDescription),
                    DeveloperNotes = existing?.DeveloperNotes
                });
            }

            SavedColumns = rebuilt;
            OriginalSavedColumns = CloneColumns(rebuilt);

            var tableMetadata = await SafeGetCatalogTableAsync(tableName);
            if (tableMetadata != null)
            {
                EditableObject.BusinessName = FirstNonBlank(EditableObject.BusinessName, tableMetadata.BusinessName) ?? EditableObject.BusinessName;
                EditableObject.BusinessDescription = FirstNonBlank(EditableObject.BusinessDescription, tableMetadata.Description) ?? EditableObject.BusinessDescription;
            }

            EnsureSelectedColumn();
            NotificationService.Notify(NotificationSeverity.Success, "Loaded from source",
                $"{rebuilt.Count} column(s) loaded from {tableName}; business metadata filled from the Excede dictionary where available. Review and Save.", 5000);
        }
        catch (Exception ex)
        {
            NotifyFailure("Fill from Excede failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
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

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
