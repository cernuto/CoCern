using CoCern.Contracts;

namespace CoCern.Storage;

public sealed record ActivitySearchRow(DateTimeOffset At, string Kind, string? Tool, bool Ok, string? Code, string? TaskTarget,
    string? WorkflowState, bool? Background, long? RequestTokens, long? ReplyTokens);

public sealed record ActivitySearchResult(ActivitySearchRow[] Rows, int Scanned, DateTimeOffset? OldestScannedAt,
    bool Truncated, long DroppedActivityEvents);

public partial class SqliteStore
{
    /// <summary>Search a bounded, newest-first slice of raw activity using the repository/time index. Never read messages or request bodies.</summary>
    public async Task<ActivitySearchResult?> SearchActivityAsync(string repositoryId, DateTimeOffset from, DateTimeOffset to,
        string? query, int limit, CancellationToken cancellationToken)
    {
        if (to <= from || to - from > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(from));
        if (limit is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(limit));
        const int scanLimit = 10_000;
        if (!await _activityGate.WaitAsync(0, cancellationToken)) return null;
        try
        {
            if (_activityConnection is null) return null;
            using var command = ActivityCommand("""
                SELECT at_ticks, kind, tool, ok, code, CASE WHEN target GLOB 'task:*' THEN target END,
                       workflow_state, background_call, request_tokens, reply_tokens
                FROM activity_log
                WHERE repository_id = $repository AND at_ticks >= $from AND at_ticks < $to
                ORDER BY at_ticks DESC, id DESC LIMIT $limit;
                """);
            command.CommandTimeout = 2;
            command.Parameters.AddWithValue("$repository", repositoryId);
            command.Parameters.AddWithValue("$from", from.UtcTicks);
            command.Parameters.AddWithValue("$to", to.UtcTicks);
            command.Parameters.AddWithValue("$limit", scanLimit + 1);
            using var reader = command.ExecuteReader();
            var rows = new List<ActivitySearchRow>(limit);
            var scanned = 0;
            var truncated = false;
            DateTimeOffset? oldest = null;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (scanned == scanLimit) { truncated = true; break; }
                scanned++;
                var at = new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero);
                oldest = at;
                var kind = reader.GetString(1);
                var tool = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (tool is not null && !RelayToolCatalog.TryGet(tool, out _)) tool = null;
                var ok = reader.GetInt64(3) != 0;
                var code = reader.GetString(4);
                if (code.Length is 0 or > 64 || !code.All(char.IsAsciiLetterOrDigit)) code = null;
                var task = reader.IsDBNull(5) ? null : reader.GetString(5);
                var state = reader.IsDBNull(6) ? null : reader.GetString(6);
                if (query is not null && !$"{kind} {tool} {(ok ? "ok" : "error")} {code} {task} {state}".Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rows.Count == limit) { truncated = true; break; }
                rows.Add(new(at, kind, tool, ok, code, task, state, reader.IsDBNull(7) ? null : reader.GetInt64(7) != 0,
                    reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9)));
            }
            return new([.. rows], scanned, oldest, truncated, DroppedActivityEvents);
        }
        finally { _activityGate.Release(); }
    }
}
