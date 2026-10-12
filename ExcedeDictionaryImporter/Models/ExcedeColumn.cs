namespace ExcedeDictionaryImporter.Models;

/// <summary>One Excede column's semantic metadata (business name + description) from the vendor data
/// dictionary. Type/size/nullability are intentionally omitted -- those come from SMO, not the dictionary.</summary>
public sealed class ExcedeColumn
{
    public string TableName { get; set; } = "";
    public string ColumnName { get; set; } = "";
    public int Ordinal { get; set; }
    public string? BusinessName { get; set; }
    public string? Description { get; set; }
}
