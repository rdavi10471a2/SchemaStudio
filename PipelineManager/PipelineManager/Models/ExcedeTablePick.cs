namespace PipelineManager.Models;

/// <summary>
/// One row in the "Add Excede to Bronze" picker: an Excede source table and whether a bronze table of the same
/// name already exists in DMS02 bronze (cross-referenced by name). The chosen table is the grid's selected row
/// (single-select), so no per-row selection state is held here.
/// </summary>
public sealed class ExcedeTablePick
{
    public ExcedeTablePick(string tableName, bool inBronze)
    {
        TableName = tableName;
        InBronze = inBronze;
    }

    public string TableName { get; }
    public bool InBronze { get; }
    public string Status => InBronze ? "In bronze" : "—";

    /// <summary>Dropdown label: table name plus an inline marker when it already exists in bronze.</summary>
    public string Display => InBronze ? $"{TableName}   ✓ in bronze" : TableName;
}
