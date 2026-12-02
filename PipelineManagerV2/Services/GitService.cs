using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PipelineManagerV2.Services;

/// <summary>
/// Minimal process wrapper over the <c>git</c> CLI (trimmed from the old PipelineManager GitService) — no shell, argv
/// array, captured stdout/stderr/exit. Used to back up a Fabric notebook's .ipynb to a local git repo before an overwrite
/// so the change can be rolled back. GitHub auth is the operator's <c>gh auth login</c> / git credential helper; nothing
/// is stored here. Every method is best-effort: a non-zero git exit is returned as <see cref="GitResult"/>, never thrown.
/// </summary>
public sealed class GitService
{
    private readonly string _git;

    public GitService(string gitExecutable = "git") => _git = gitExecutable;

    public async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _git,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new GitResult(-1, "", ex.Message);   // -1 = git could not be started (not installed / not on PATH)
        }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return new GitResult(proc.ExitCode, stdout.ToString().TrimEnd('\r', '\n'), stderr.ToString().TrimEnd('\r', '\n'));
    }

    public async Task<bool> IsRepositoryAsync(string directory, CancellationToken ct = default)
    {
        var r = await RunAsync(directory, new[] { "rev-parse", "--is-inside-work-tree" }, ct).ConfigureAwait(false);
        return r.Ok && r.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    // Initialize a brand-new git repo in an existing (empty) directory, naming the initial branch. Used to bootstrap the
    // generated-output repo the first time the operator writes to a folder that isn't a repo yet.
    public Task<GitResult> InitAsync(string directory, string initialBranch = "main", CancellationToken ct = default)
        => RunAsync(directory, new[] { "init", "-b", initialBranch }, ct);

    public Task<GitResult> StageAsync(string directory, string path, CancellationToken ct = default)
        => RunAsync(directory, new[] { "add", "--", path }, ct);

    public Task<GitResult> CommitAsync(string directory, string message, CancellationToken ct = default)
        => RunAsync(directory, new[] { "commit", "-m", message }, ct);

    public Task<GitResult> PushAsync(string directory, CancellationToken ct = default)
        => RunAsync(directory, new[] { "push" }, ct);

    // Raw content of a path at a revision spec ("HEAD:notebooks/x.ipynb", "&lt;hash&gt;:notebooks/x.ipynb") — for rollback.
    public async Task<string> ShowAsync(string directory, string spec, CancellationToken ct = default)
    {
        var r = await RunAsync(directory, new[] { "show", spec }, ct).ConfigureAwait(false);
        return r.Ok ? r.StdOut : "";
    }

    // Porcelain status, optionally scoped to a pathspec. Empty StdOut == clean (nothing uncommitted) under that path — used
    // to warn when a table's committed scripts lag its working copy before promoting them.
    public Task<GitResult> StatusAsync(string directory, string? pathspec = null, CancellationToken ct = default)
        => pathspec is null
            ? RunAsync(directory, new[] { "status", "--porcelain" }, ct)
            : RunAsync(directory, new[] { "status", "--porcelain", "--", pathspec }, ct);
}

public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}
