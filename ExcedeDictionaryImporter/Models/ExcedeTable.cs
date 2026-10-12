namespace ExcedeDictionaryImporter.Models;

/// <summary>One Excede table's semantic metadata, parsed from the vendor data dictionary.
/// Physical shape (type/size/nullability) is deliberately absent -- SMO gives us that from the live DB.</summary>
public sealed class ExcedeTable
{
    public string TableName { get; set; } = "";
    public string? Module { get; set; }
    public string? BusinessName { get; set; }
    public string? Description { get; set; }
    public string? Grain { get; set; }
    public string? PrimaryKey { get; set; }
}
