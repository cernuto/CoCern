using System.ComponentModel;
using System.Text;
using CoCern.Core;

namespace CoCern.Host;

/// <summary>
/// The caller supplies the authorized repository ID. Only read committed objects in its
/// registered clone. Resolution checks a location, never the meaning of a claim.
/// </summary>
internal sealed class GitEvidenceReader(DocRepositoryRegistry repositories, GitCli git) : ISourceEvidenceReader
{
    private const int MaxBlobBytes = 2 * 1024 * 1024;
    private const int MaxPaths = 512;
    private const int MaxListingBytes = 128 * 1024;
    private static readonly GitEvidenceCheck Unavailable = new("unavailable", "unknown");
    private static readonly GitChangedPaths NoDiff = new([], false, false);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public async Task<GitEvidenceCheck> CheckAsync(string repositoryId, string commit, string? path,
        int? startLine, int? endLine, CancellationToken ct)
    {
        if (!IsSha(commit) || path is not null && !SafePath(path) ||
            startLine is <= 0 || endLine is <= 0 || endLine < startLine ||
            endLine.HasValue && !startLine.HasValue || startLine.HasValue && path is null)
            return new("invalid", "unknown");
        if (repositories.Find(repositoryId) is not { } repo) return Unavailable;
        commit = commit.ToLowerInvariant();
        try
        {
            if (!await IsCommitAsync(repo, commit, ct)) return new("missing_commit", "unknown");
            if (path is null) return new("confirmed", "unknown");
            var pinned = await BlobAsync(repo, commit, path, ct);
            if (!pinned.Available) return Unavailable;
            if (pinned.Id is null) return new("missing_path", "unknown");
            if (startLine is int first)
            {
                var blob = await RunAsync(repo, ["cat-file", "blob", pinned.Id], MaxBlobBytes, ct);
                if (blob.ExitCode != 0 || blob.Truncated || blob.Output.Contains((byte)0)) return Unavailable;
                // Git counts LF-delimited lines and a final unterminated line.
                var lines = blob.Output.AsSpan().Count((byte)'\n');
                if (blob.Output.Length > 0 && blob.Output[^1] != '\n') lines++;
                if ((endLine ?? first) > lines) return new("missing_lines", "unknown");
            }
            return new("confirmed", await FreshnessAsync(repo, commit, path, pinned.Id, ct));
        }
        catch (Exception ex) when (ReadFailed(ex)) { return Unavailable; }
    }

    private async Task<string> FreshnessAsync(DocRepository repo, string commit, string path, string blob, CancellationToken ct)
    {
        try
        {
            var head = await HeadAsync(repo, repo.Branch, ct);
            if (head is null) return "unknown";
            if (head == commit) return "unchanged";
            var current = await BlobAsync(repo, head, path, ct);
            if (!current.Available) return "unknown";
            if (current.Id is null) return "deleted";
            return current.Id == blob ? "unchanged" : "modified";
        }
        catch (Exception ex) when (ReadFailed(ex)) { return "unknown"; }
    }

    public async Task<GitChangedPaths> ChangesAsync(string repositoryId, string baseCommit, string? headCommit,
        string? branch, CancellationToken ct)
    {
        if (!IsSha(baseCommit) || repositories.Find(repositoryId) is not { } repo) return NoDiff;
        try
        {
            baseCommit = baseCommit.ToLowerInvariant();
            // Never replace a missing pinned object with a later branch tip.
            var head = headCommit?.ToLowerInvariant() ?? await HeadAsync(repo, branch ?? repo.Branch, ct);
            if (head is null || !IsSha(head) || !await IsCommitAsync(repo, baseCommit, ct) ||
                !await IsCommitAsync(repo, head, ct)) return NoDiff;
            var diff = await RunAsync(repo, ["diff", "--name-only", "-z", "--no-ext-diff", "--no-textconv",
                "--no-renames", "--ignore-submodules=none", baseCommit, head, "--"], MaxListingBytes, ct);
            if (diff.ExitCode != 0 && !diff.Truncated) return NoDiff;
            // GitCli stops the child at the byte limit. Keep only complete NUL-delimited names.
            var paths = new List<string>();
            var partial = diff.Truncated;
            var offset = 0;
            while (offset < diff.Output.Length)
            {
                var end = Array.IndexOf(diff.Output, (byte)0, offset);
                if (end < 0 || paths.Count == MaxPaths) { partial = true; break; }
                try
                {
                    var path = StrictUtf8.GetString(diff.Output, offset, end - offset);
                    if (SafePath(path)) paths.Add(path);
                    else partial = true;
                }
                catch (DecoderFallbackException) { partial = true; }
                offset = end + 1;
            }
            return new(paths.ToArray(), true, partial);
        }
        catch (Exception ex) when (ReadFailed(ex)) { return NoDiff; }
    }

    public async Task<string?> LastCommitAsync(string repositoryId, string path, int? line, CancellationToken ct)
    {
        if (!SafePath(path) || line is <= 0 || repositories.Find(repositoryId) is not { } repo) return null;
        try
        {
            var head = await HeadAsync(repo, repo.Branch, ct);
            if (head is null) return null;
            GitResult result;
            if (line is int number)
            {
                if ((await BlobAsync(repo, head, path, ct)).Id is null) return null;
                result = await RunAsync(repo, ["-c", "blame.ignoreRevsFile=", "blame", "--no-textconv", "--incremental",
                    "-L", $"{number},{number}", head, "--", path], 16 * 1024, ct);
            }
            else
            {
                result = await RunAsync(repo, ["log", "-1", "--no-show-signature", "--no-textconv", "--no-ext-diff",
                    "--format=%H", head, "--", path], 256, ct);
            }
            if (result.ExitCode != 0 || result.Truncated) return null;
            var sha = result.Text.Trim().Split(' ', 2)[0];
            return IsSha(sha) ? sha : null;
        }
        catch (Exception ex) when (ReadFailed(ex)) { return null; }
    }

    private async Task<string?> HeadAsync(DocRepository repo, string branch, CancellationToken ct)
    {
        if (!DocGlob.SafeRef(branch) || branch.Any(char.IsControl)) return null;
        var result = await RunAsync(repo, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}"], 128, ct);
        var sha = result.Text.Trim();
        return result.ExitCode == 0 && IsSha(sha) ? sha : null;
    }

    private async Task<bool> IsCommitAsync(DocRepository repo, string sha, CancellationToken ct)
    {
        // Require the resolved commit's exact ID. A tag or a 40-digit abbreviation
        // in a SHA-256 clone is not a pinned commit.
        var result = await RunAsync(repo, ["rev-parse", "--verify", "--quiet", sha + "^{commit}"], 128, ct);
        if (result.ExitCode is not (0 or 1)) throw new IOException("Git could not read the registered clone.");
        return result.ExitCode == 0 && result.Text.Trim() == sha;
    }

    // ls-tree with a literal path distinguishes an absent file from a failed read.
    // Never follow a symlink or enter a submodule.
    private async Task<(bool Available, string? Id)> BlobAsync(DocRepository repo, string commit, string path, CancellationToken ct)
    {
        var result = await RunAsync(repo, ["ls-tree", "-z", "--full-tree", commit, "--", path], 2048, ct);
        if (result.ExitCode != 0 || result.Truncated) return (false, null);
        if (result.Output.Length == 0) return (true, null);
        var fields = result.Text.Split('\t', 2);
        if (fields.Length != 2 || fields[1] != path + "\0") return (false, null);
        var header = fields[0].Split(' ');
        return header is ["100644" or "100755", "blob", var id] && IsSha(id) ? (true, id) : (true, null);
    }

    private Task<GitResult> RunAsync(DocRepository repo, string[] args, int cap, CancellationToken ct)
    {
        // Explicit --git-dir prevents Git from walking up into a parent clone if this
        // registered checkout was removed. Also support linked worktrees and bare clones.
        var dotGit = Path.Combine(repo.ClonePath, ".git");
        var directory = Directory.Exists(dotGit) || File.Exists(dotGit) ? ".git" : ".";
        return git.RunAsync(repo.ClonePath, ["--git-dir=" + directory, "--no-replace-objects", "--literal-pathspecs", .. args],
            cap, null, ct);
    }

    private static bool SafePath(string path) =>
        DocGlob.SafePath(path) && !path.Contains(':') && !path.Any(char.IsControl);

    private static bool IsSha(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    private static bool ReadFailed(Exception ex) =>
        ex is IOException or Win32Exception or InvalidOperationException or TimeoutException or UnauthorizedAccessException;
}
