using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PipelineManager.Models;

/// <summary>
/// A source column's inclusion choice for the silver/gold layers, persisted in dbo._ExcedeETLColumn. Bronze always
/// keeps every column; <see cref="Included"/> controls whether the column flows to silver/gold, and
/// <see cref="ExcludeNote"/> records WHY a column was left out. <see cref="SqlType"/> comes from the live source
/// introspection (not stored on load) and is snapshotted to _ExcedeETLColumn.SourceType on save.
/// Raises <see cref="PropertyChanged"/> so the grid's two-way edits can drive an "unsaved selections" indicator.
/// </summary>
public sealed class ExcedeColumnChoice : INotifyPropertyChanged
{
    private string _columnName = "";
    private string _sqlType = "";
    private bool _included = true;
    private string? _excludeNote;
    private int _ordinal;

    public string ColumnName { get => _columnName; set => Set(ref _columnName, value); }
    public string SqlType { get => _sqlType; set => Set(ref _sqlType, value); }
    public bool Included { get => _included; set => Set(ref _included, value); }
    public string? ExcludeNote { get => _excludeNote; set => Set(ref _excludeNote, value); }
    public int Ordinal { get => _ordinal; set => Set(ref _ordinal, value); }

    /// <summary>Reference-only business metadata from the Excede dictionary catalog, shown in the grid to guide the
    /// include/exclude choice. Set at load; NOT persisted to _ExcedeETLColumn (the catalog is the source of truth).</summary>
    public string? BusinessName { get; set; }
    public string? BusinessDescription { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
