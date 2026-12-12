using CoCern.Contracts;
using CoCern.Core;

namespace CoCern.Storage;

public sealed partial class SqliteStore : ITaskCandidateSource
{
    // Use the same committed FTS projection as search. Never read message or per-session rows.
    public async Task<IReadOnlyList<TaskCandidate>> TaskCandidatesAsync(string repositoryId, string? status, CancellationToken ct)
    {
        if (!_searchOptions.Enabled || string.IsNullOrEmpty(repositoryId)) return [];
        await _searchGate.WaitAsync(ct);
        try
        {
            if (_searchConnection is not { } connection) return [];
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT state_name, grain_key, doc_id, status, title, substr(body,1,640)
                FROM search_index
                WHERE repository_id=$repo AND kind=$kind AND owner_session IS NULL
                  AND ($status='' OR status=$status)
                ORDER BY rowid DESC LIMIT 256
                """;
            command.Parameters.AddWithValue("$repo", repositoryId);
            command.Parameters.AddWithValue("$kind", SearchKinds.Task);
            command.Parameters.AddWithValue("$status", status ?? "");
            using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<TaskCandidate>();
            while (await reader.ReadAsync(ct))
                rows.Add(new(BoardId(reader.GetString(0), reader.GetString(1)) ?? "default",
                    reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)));
            return rows;
        }
        finally { _searchGate.Release(); }
    }
}
