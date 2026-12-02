using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PipelineManagerV2.Services;

/// <summary>
/// Writes ALL generated code for a table into the source-control repo under a stable layout, so every layer is versioned
/// and any change can be rolled back from git history:
/// <code>
///   &lt;repo&gt;/&lt;Table&gt;/&lt;Layer&gt;/&lt;object&gt;.sql           (one file per generated SQL object)
///   &lt;repo&gt;/&lt;Table&gt;/notebook/&lt;NotebookName&gt;.ipynb   (the lakehouse notebook)
///   &lt;repo&gt;/&lt;Table&gt;/notebook/&lt;NotebookName&gt;.py      (readable cell source — diffs cleanly)
/// </code>
/// It only writes files (committing/pushing is the caller's job via <see cref="GitService"/>) and returns the repo-relative
/// paths it wrote, so the caller can stage exactly those.
/// </summary>
public static class RepoWriter
{
    public sealed record SqlTier(string Layer, IReadOnlyList<GeneratedArtifact> Artifacts, IReadOnlyList<string> ObjectNames);

    /// <summary>One repo file the generator would write: its repo-relative path (forward slashes) and full content.</summary>
    public sealed record RepoFile(string RelPath, string Content);

    /// <summary>
    /// Computes the exact (path, content) set this table WOULD write, without touching disk. Lets the caller diff each
    /// file against the committed version before deciding to write — the "compare before overwrite" gate.
    /// </summary>
    public static IReadOnlyList<RepoFile> PlanTableFiles(
        string table,
        IReadOnlyList<SqlTier> sqlTiers,
        string? notebookName,
        string? notebookIpynb,
        string? notebookText = null)
    {
        var files = new List<RepoFile>();
        var tableFolder = Sanitize(table);

        // Everything for a table lives under <Table>/ — the SQL layers plus the notebook — so one folder holds the whole table.
        foreach (var tier in sqlTiers)
        {
            var layerFolder = Sanitize(tier.Layer);
            for (var i = 0; i < tier.Artifacts.Count && i < tier.ObjectNames.Count; i++)
            {
                var sql = string.Join(Environment.NewLine + "GO" + Environment.NewLine, tier.Artifacts[i].Batches);
                var fileName = Sanitize(tier.ObjectNames[i]) + ".sql";
                files.Add(new RepoFile($"{tableFolder}/{layerFolder}/{fileName}", sql));
            }
        }

        if (!string.IsNullOrWhiteSpace(notebookName))
        {
            var nb = Sanitize(notebookName);
            if (!string.IsNullOrWhiteSpace(notebookIpynb))
            {
                files.Add(new RepoFile($"{tableFolder}/notebook/{nb}.ipynb", notebookIpynb!));
            }
            if (!string.IsNullOrWhiteSpace(notebookText))
            {
                files.Add(new RepoFile($"{tableFolder}/notebook/{nb}.py", notebookText!));   // readable cell source — diffs cleanly
            }
        }

        return files;
    }

    /// <summary>Writes a planned file set to disk (creating folders), returning the repo-relative paths written.</summary>
    public static async Task<IReadOnlyList<string>> WriteFilesAsync(string repoFolder, IReadOnlyList<RepoFile> files)
    {
        var written = new List<string>();
        foreach (var file in files)
        {
            var full = Path.Combine(repoFolder, file.RelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, file.Content);
            written.Add(file.RelPath);
        }
        return written;
    }

    public static Task<IReadOnlyList<string>> WriteTableAsync(
        string repoFolder,
        string table,
        IReadOnlyList<SqlTier> sqlTiers,
        string? notebookName,
        string? notebookIpynb,
        string? notebookText = null)
        => WriteFilesAsync(repoFolder, PlanTableFiles(table, sqlTiers, notebookName, notebookIpynb, notebookText));

    /// <summary>The repo-relative path (forward slashes) of a table's notebook .ipynb — for reading the committed notebook
    /// back to deploy it as-is. Mirrors the layout PlanTableFiles writes: &lt;Table&gt;/notebook/&lt;NotebookName&gt;.ipynb.</summary>
    public static string NotebookIpynbRelPath(string table, string notebookName)
        => $"{Sanitize(table)}/notebook/{Sanitize(notebookName)}.ipynb";

    // Replace characters that are invalid in a file name (keeps dots, so dbo.COTRM / VVG_Bronze.staging.COTRM_Load stay readable).
    private static string Sanitize(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(c, '_');
        }
        return value;
    }
}
