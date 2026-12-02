namespace PipelineManagerV2.Models;

/// <summary>
/// One row of the column-exclusion control table (dbo._ExcedeETLColumnFilter): a NAME-based rule. A source column whose
/// name matches <see cref="Expression"/> (a case-insensitive regex — a plain word matches as a substring) is auto-excluded
/// from silver/gold. <see cref="Enabled"/> toggles it without deleting; <see cref="Note"/> is a human label. Edited in the
/// rules editor; loaded into <see cref="Services.ColumnFilterRules"/> at startup.
/// </summary>
public sealed class ColumnFilterRule : ObservableObject
{
    private int _filterId;
    private string _expression = "";
    private string? _note;
    private bool _enabled = true;

    public int FilterId { get => _filterId; set => SetField(ref _filterId, value); }
    public string Expression { get => _expression; set => SetField(ref _expression, value); }
    public string? Note { get => _note; set => SetField(ref _note, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
}
