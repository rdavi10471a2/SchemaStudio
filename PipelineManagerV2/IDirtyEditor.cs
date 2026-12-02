using System.Threading.Tasks;

namespace PipelineManagerV2;

/// <summary>
/// A detail editor hosted in the tree shell that can report unsaved changes and persist them. The shell checks this
/// before switching tree nodes so edits aren't silently lost.
/// </summary>
public interface IDirtyEditor
{
    /// <summary>True when there are edits not yet saved.</summary>
    bool IsDirty { get; }

    /// <summary>Persists the current edits; returns true on success.</summary>
    Task<bool> SaveAsync();
}
