using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace PipelineManager.Services;

/// <summary>
/// Thin wrapper over the <c>git</c> and <c>gh</c> command-line tools (mirrors ClaudeWorkbench's GitService):
/// each operation launches the executable as a child process with an argv array -- no shell, so there is no
/// injection surface -- and captures stdout/stderr/exit code. GitHub auth is NOT handled here: the operator
/// runs <c>gh auth login</c> once and git's credential helper carries the HTTPS credential for push/pull.
/// This drives the generated-SQL repo (write on Generate, commit on Apply, push on Sync, diff for review).
/// </summary>
public sealed partial class GitService
{
    private const char Unit = ''; // ASCII unit separator, for safe git-log field splitting.
    private readonly string gitExecutable;

    public GitService(string gitExecutable = "git")
    {
        this.gitExecutable = gitExecutable;
    }

    // Core exec: run git in workingDirectory with args; capture stdout/stderr/exit.
    // Never throws for a non-zero git exit -- the caller inspects GitResult.Ok.
    public Task<GitResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default)
        => RunExecutableAsync(gitExecutable, workingDirectory, args, cancellationToken);

    // Shared child-process plumbing, parameterized on the executable so the same no-shell, argv-array,
    // captured-output path serves both `git` and `gh`. workingDirectory may be null for repo-independent commands.
    private static async Task<GitResult> RunExecutableAsync(
        string fileName,
        string? workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        StringBuilder stdout = new();
        StringBuilder stderr = new();
        using Process process = new() { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception exception)
        {
            // -1 is our sentinel for "the executable could not be started" (e.g. git/gh not on PATH),
            // distinct from the tool running and reporting a non-zero exit.
            return new GitResult(-1, string.Empty, exception.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new GitResult(
            process.ExitCode,
            stdout.ToString().TrimEnd('\r', '\n'),
            stderr.ToString().TrimEnd('\r', '\n'));
    }

    // --- repository identity ----------------------------------------------
    public async Task<bool> IsRepositoryAsync(string directory, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["rev-parse", "--is-inside-work-tree"], cancellationToken)
            .ConfigureAwait(false);
        return result.Ok && result.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> HasRemoteAsync(string directory, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["remote"], cancellationToken).ConfigureAwait(false);
        return result.Ok && result.StdOut.Trim().Length > 0;
    }

    public Task<GitResult> InitAsync(string directory, string defaultBranch = "main", CancellationToken cancellationToken = default)
        => RunAsync(directory, ["init", "-b", defaultBranch], cancellationToken);

    // True once the repo has at least one commit (HEAD resolves).
    public async Task<bool> HasCommitsAsync(string directory, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["rev-parse", "--verify", "HEAD"], cancellationToken).ConfigureAwait(false);
        return result.Ok;
    }

    // --- GitHub (gh CLI) ---------------------------------------------------
    // Create a NEW GitHub repository from this local repo, wire it as `origin`, and push the current branch,
    // all in one `gh` call. Requires the GitHub CLI installed and authenticated. A -1 exit means gh could not start.
    public Task<GitResult> CreateGitHubRepoAsync(string directory, string name, bool isPrivate, CancellationToken cancellationToken = default)
        => RunExecutableAsync(
            "gh",
            directory,
            ["repo", "create", name, "--source", ".", "--remote", "origin", "--push", isPrivate ? "--private" : "--public"],
            cancellationToken);

    // GitHub CLI login state (machine-wide, repo-independent):
    //   null  = unknown (gh missing / could not launch) -- NOT "signed out"
    //   true  = logged in
    //   false = ran, but not authenticated
    public async Task<bool?> GetGitHubAuthAsync(CancellationToken cancellationToken = default)
    {
        GitResult result = await RunExecutableAsync("gh", null, ["auth", "status"], cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == -1)
        {
            return null;
        }

        return result.Ok
            || result.StdOut.Contains("Logged in to", StringComparison.OrdinalIgnoreCase)
            || result.StdErr.Contains("Logged in to", StringComparison.OrdinalIgnoreCase);
    }

    // --- status ------------------------------------------------------------
    public async Task<GitStatus> GetStatusAsync(string directory, CancellationToken cancellationToken = default)
    {
        GitResult status = await RunAsync(
            directory,
            ["status", "--porcelain=v1", "--branch"],
            cancellationToken).ConfigureAwait(false);
        if (status.ExitCode == -1)
        {
            return GitStatus.Unavailable(string.IsNullOrWhiteSpace(status.StdErr)
                ? "The git executable could not be started. Is git installed and on PATH?"
                : status.StdErr);
        }

        if (!status.Ok)
        {
            return GitStatus.NotARepository;
        }

        bool hasRemote = await HasRemoteAsync(directory, cancellationToken).ConfigureAwait(false);
        return ParseStatus(status.StdOut, hasRemote);
    }

    // --- staging / commit / push / sync -----------------------------------
    public Task<GitResult> StageAsync(string directory, string path, CancellationToken cancellationToken = default)
        => RunAsync(directory, ["add", "--", path], cancellationToken);

    public Task<GitResult> StageAllAsync(string directory, CancellationToken cancellationToken = default)
        => RunAsync(directory, ["add", "-A"], cancellationToken);

    public async Task<GitResult> CommitAsync(string directory, string message, bool stageAll, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return new GitResult(-1, string.Empty, "Commit message must not be empty.");
        }

        if (stageAll)
        {
            GitResult stage = await StageAllAsync(directory, cancellationToken).ConfigureAwait(false);
            if (!stage.Ok)
            {
                return stage;
            }
        }

        return await RunAsync(directory, ["commit", "-m", message], cancellationToken).ConfigureAwait(false);
    }

    public Task<GitResult> PushAsync(
        string directory,
        string? remote = null,
        string? branch = null,
        CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(remote) && !string.IsNullOrWhiteSpace(branch)
            ? RunAsync(directory, ["push", "-u", remote, branch], cancellationToken)
            : RunAsync(directory, ["push"], cancellationToken);

    public Task<GitResult> FetchAsync(string directory, CancellationToken cancellationToken = default)
        => RunAsync(directory, ["fetch", "--prune"], cancellationToken);

    public Task<GitResult> PullAsync(string directory, CancellationToken cancellationToken = default)
        => RunAsync(directory, ["pull", "--ff-only"], cancellationToken);

    // --- diff --------------------------------------------------------------
    // Unified diff text for one path: worktree-vs-index normally; the whole file as additions when untracked.
    public async Task<string> DiffTextAsync(
        string directory,
        string path,
        bool untracked,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = untracked
            ? ["diff", "--no-index", "--", "/dev/null", path]
            : ["diff", "--", path];

        GitResult result = await RunAsync(directory, args, cancellationToken).ConfigureAwait(false);
        // --no-index exits 1 when the files differ; that is expected and StdOut is valid.
        if (!string.IsNullOrEmpty(result.StdOut))
        {
            return result.StdOut;
        }

        return result.Ok || untracked ? result.StdOut : result.StdErr;
    }

    // Raw content of a path at a git revision spec ("HEAD:foo.sql" = committed). Returns empty when the object
    // does not exist (e.g. a brand-new file has no HEAD version). Used to build a side-by-side diff/merge.
    public async Task<string> ShowAsync(string directory, string spec, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["show", spec], cancellationToken).ConfigureAwait(false);
        return result.Ok ? result.StdOut : string.Empty;
    }

    // --- log / history -----------------------------------------------------
    // Recent commits, newest first, for the in-app history view. Fields are joined on the ASCII unit separator so a
    // commit subject containing spaces/pipes never breaks the split.
    public async Task<IReadOnlyList<GitCommit>> LogAsync(string directory, int count = 50, CancellationToken cancellationToken = default)
    {
        int take = Math.Clamp(count, 1, 200);
        GitResult result = await RunAsync(
            directory,
            ["log", $"-n{take}", $"--pretty=format:%h{Unit}%s{Unit}%an{Unit}%ar"],
            cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return [];
        }

        List<GitCommit> commits = [];
        foreach (string line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(Unit);
            if (parts.Length >= 4)
            {
                commits.Add(new GitCommit(parts[0], parts[1], parts[2], parts[3]));
            }
        }

        return commits;
    }

    // Files touched by a single commit, with each file's change status. --root so the first commit lists its files as
    // additions instead of coming back empty. Renames are not detected, so a rename shows as a delete + an add.
    public async Task<IReadOnlyList<GitCommitFile>> CommitFilesAsync(string directory, string hash, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(
            directory,
            ["diff-tree", "--root", "--no-commit-id", "--name-status", "-r", hash],
            cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return [];
        }

        List<GitCommitFile> files = [];
        foreach (string line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<status>\t<path>" -- status is a single letter (A/M/D/T/...). Take the first char and the last field.
            int tab = line.IndexOf('\t');
            if (tab <= 0)
            {
                continue;
            }

            char status = line[0];
            string path = line[(tab + 1)..].Trim();
            if (path.Length > 0)
            {
                files.Add(new GitCommitFile(status, path));
            }
        }

        return files;
    }

    // All tracked files, repo-relative with forward slashes -- the directory tree for the in-app repo browser.
    public async Task<IReadOnlyList<string>> ListFilesAsync(string directory, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["ls-files"], cancellationToken).ConfigureAwait(false);
        return result.Ok
            ? result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    // Full hash of the most recent commit that touched a path (empty if the file has no committed history yet).
    public async Task<string> LastCommitForFileAsync(string directory, string path, CancellationToken cancellationToken = default)
    {
        GitResult result = await RunAsync(directory, ["log", "-n1", "--format=%H", "--", path], cancellationToken).ConfigureAwait(false);
        return result.Ok ? result.StdOut.Trim() : "";
    }

    private static GitStatus ParseStatus(string porcelain, bool hasRemote)
    {
        string? branch = null;
        string? upstream = null;
        int ahead = 0;
        int behind = 0;
        List<GitChange> changes = [];

        foreach (string rawLine in porcelain.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                string info = line[3..];

                Match ab = AheadBehindRegex().Match(info);
                if (ab.Success)
                {
                    if (ab.Groups["ahead"].Success)
                    {
                        ahead = int.Parse(ab.Groups["ahead"].Value);
                    }

                    if (ab.Groups["behind"].Success)
                    {
                        behind = int.Parse(ab.Groups["behind"].Value);
                    }

                    info = info[..ab.Index].TrimEnd();
                }

                const string noCommits = "No commits yet on ";
                if (info.StartsWith(noCommits, StringComparison.Ordinal))
                {
                    branch = info[noCommits.Length..].Trim();
                }
                else if (info.Contains("...", StringComparison.Ordinal))
                {
                    int sep = info.IndexOf("...", StringComparison.Ordinal);
                    branch = info[..sep];
                    upstream = info[(sep + 3)..].Trim();
                }
                else
                {
                    branch = info.Trim();
                }

                continue;
            }

            // "XY path" -- X = index (staged) status, Y = work-tree (unstaged) status.
            if (line.Length >= 3)
            {
                char index = line[0];
                char workTree = line[1];
                string path = line[3..];
                int arrow = path.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow >= 0)
                {
                    path = path[(arrow + 4)..];
                }

                changes.Add(new GitChange(index, workTree, path.Trim('"')));
            }
        }

        return new GitStatus(true, branch, upstream, ahead, behind, hasRemote, changes);
    }

    [GeneratedRegex(@"\[(?:ahead (?<ahead>\d+))?(?:, )?(?:behind (?<behind>\d+))?\]")]
    private static partial Regex AheadBehindRegex();
}

// Result of a single git/gh invocation. Ok == process exited 0.
public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

// One changed path in porcelain terms: Index = staged status, WorkTree = unstaged.
public sealed record GitChange(char Index, char WorkTree, string Path)
{
    public bool IsStaged => Index != ' ' && Index != '?';

    public bool IsUnstaged => WorkTree != ' ';

    public bool IsUntracked => Index == '?' && WorkTree == '?';
}

// A snapshot of the generated-SQL repo's state for the Git panel.
public sealed record GitStatus(
    bool IsRepository,
    string? Branch,
    string? Upstream,
    int Ahead,
    int Behind,
    bool HasRemote,
    IReadOnlyList<GitChange> Changes,
    bool GitAvailable = true,
    string? Error = null)
{
    public static GitStatus NotARepository { get; } = new(false, null, null, 0, 0, false, []);

    // git could not be launched at all (not installed / not on PATH).
    public static GitStatus Unavailable(string error) =>
        new(false, null, null, 0, 0, false, [], GitAvailable: false, Error: error);

    public bool HasChanges => Changes.Count > 0;
}

// One row of `git log` for the history view.
public sealed record GitCommit(string Hash, string Subject, string Author, string RelativeDate);

// One file changed by a commit. Status is git's name-status letter: A(dded), M(odified), D(eleted), T(ype change), etc.
public sealed record GitCommitFile(char Status, string Path)
{
    public bool IsAdded => Status == 'A';

    public bool IsDeleted => Status == 'D';
}
