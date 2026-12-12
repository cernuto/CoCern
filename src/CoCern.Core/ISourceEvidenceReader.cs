namespace CoCern.Core;

/// <summary>Reads only committed objects from the repository already authorized for this request.</summary>
public interface ISourceEvidenceReader
{
    Task<GitEvidenceCheck> CheckAsync(string repositoryId, string commit, string? path, int? startLine, int? endLine, CancellationToken ct);
    Task<GitChangedPaths> ChangesAsync(string repositoryId, string baseCommit, string? headCommit, string? branch, CancellationToken ct);
    Task<string?> LastCommitAsync(string repositoryId, string path, int? line, CancellationToken ct);
}

public sealed record GitEvidenceCheck(string Status, string Freshness);
public sealed record GitChangedPaths(string[] Paths, bool Available, bool Truncated);
