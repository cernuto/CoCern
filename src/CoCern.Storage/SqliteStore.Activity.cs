using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using CoCern.Contracts;
using CoCern.Core;

namespace CoCern.Storage;

/// <summary>Activity telemetry settings. Recording never blocks a call; a full queue drops events.</summary>
public sealed record ActivityOptions
{
    /// <summary>Record tool calls and wakes. Default on: telemetry changes no reply.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Raw <c>activity_log</c> rows older than this are rolled into <c>activity_daily</c> and deleted.</summary>
    public int RetentionDays { get; init; } = 30;
    /// <summary>Completed UTC days of quiet successful background status reads kept raw; 0 disables early rollup. At least the latest 24 hours remain raw.</summary>
    public int BackgroundRetentionDays { get; init; } = 1;
    internal int QueueCapacity { get; init; } = RelayLimits.ActivityQueueCapacity;
    internal TimeSpan BatchInterval { get; init; } = TimeSpan.FromMilliseconds(RelayLimits.ActivityBatchMilliseconds);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>
/// Telemetry beside the grain state: an <c>activity_log</c> fed by a bounded queue and a background writer that inserts batches in its
/// own short transactions, a daily rollup into <c>activity_daily</c>, and the hub-side counters derived from those rows.
/// </summary>
public sealed partial class SqliteStore : IActivitySink, IActivityCounterSource
{
    private static readonly TimeSpan RollupInterval = TimeSpan.FromHours(RelayLimits.ActivityRollupHours);

    private const string ActivitySchema = """
        CREATE TABLE IF NOT EXISTS activity_log (
            id INTEGER PRIMARY KEY,
            at_ticks INTEGER NOT NULL,
            kind TEXT NOT NULL,
            repository_id TEXT NOT NULL,
            session_id TEXT,
            role TEXT,
            tool TEXT,
            ok INTEGER NOT NULL,
            code TEXT NOT NULL,
            request_bytes INTEGER NOT NULL,
            reply_bytes INTEGER NOT NULL,
            duration_ms REAL NOT NULL,
            input_tokens INTEGER,
            output_tokens INTEGER,
            request_id TEXT,
            target TEXT,
            content_hash TEXT,
            workflow_state TEXT,
            offer_target TEXT,
            request_tokens INTEGER,
            reply_tokens INTEGER,
            background_call INTEGER,
            call_origin TEXT,
            watcher_read_reason TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_activity_log_at ON activity_log(at_ticks);
        CREATE INDEX IF NOT EXISTS ix_activity_log_repository ON activity_log(repository_id, at_ticks);
        CREATE INDEX IF NOT EXISTS ix_activity_log_session_call ON activity_log(repository_id, session_id, at_ticks DESC) WHERE kind = 'call' AND ok = 1;
        CREATE INDEX IF NOT EXISTS ix_activity_log_direct_message ON activity_log(at_ticks DESC, id DESC) WHERE kind = 'call' AND ok = 1 AND tool = 'send_message' AND target GLOB 'message:*';
        CREATE TABLE IF NOT EXISTS activity_daily (
            day TEXT NOT NULL,
            repository_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            role TEXT NOT NULL,
            tool TEXT NOT NULL,
            calls INTEGER NOT NULL,
            errors INTEGER NOT NULL,
            request_bytes INTEGER NOT NULL,
            reply_bytes INTEGER NOT NULL,
            duration_ms REAL NOT NULL,
            input_tokens INTEGER NOT NULL,
            output_tokens INTEGER NOT NULL,
            PRIMARY KEY (day, repository_id, kind, role, tool)
        );

        """;

    /// <summary>
    /// Columns added to <c>activity_log</c> after schema 2 was first written. Schema 2 has not shipped, so they join it rather than a
    /// schema 3; a development database already at 2 gets them here, once, by checking <c>pragma table_info</c>.
    /// </summary>
    private static readonly (string Column, string Type)[] LateActivityColumns = [("request_tokens", "INTEGER"), ("reply_tokens", "INTEGER"), ("background_call", "INTEGER"), ("call_origin", "TEXT"), ("watcher_read_reason", "TEXT")];
    // Keep the original totals and primary key. Historical totals have zero classified counts, so their origin stays unknown.
    private static readonly string[] OriginDailyColumns = ["model_calls", "background_calls", "model_request_bytes", "background_request_bytes", "model_reply_bytes", "background_reply_bytes"];

    private void AddLateActivityColumns(SqliteTransaction transaction)
    {
        AddColumns("activity_log", LateActivityColumns);
        AddColumns("activity_daily", OriginDailyColumns.Select(column => (column, "INTEGER NOT NULL DEFAULT 0")));
        using (var origins = Command("""
            CREATE TABLE IF NOT EXISTS activity_origin_daily (
                day TEXT NOT NULL, repository_id TEXT NOT NULL, tool TEXT NOT NULL, call_origin TEXT NOT NULL,
                calls INTEGER NOT NULL, request_bytes INTEGER NOT NULL, reply_bytes INTEGER NOT NULL,
                PRIMARY KEY (day, repository_id, tool, call_origin)
            );
            """, transaction)) origins.ExecuteNonQuery();
        // Seed the pre-upgrade daily counts once. Their reasons were never recorded.
        using (var exists = Command("SELECT 1 FROM sqlite_schema WHERE type='table' AND name='activity_watcher_reason_daily';", transaction))
        {
            if (exists.ExecuteScalar() is null)
            {
                using var reasons = Command("""
                    CREATE TABLE activity_watcher_reason_daily (
                        day TEXT NOT NULL, repository_id TEXT NOT NULL, reason TEXT NOT NULL, calls INTEGER NOT NULL,
                        PRIMARY KEY (day, repository_id, reason)
                    );
                    INSERT INTO activity_watcher_reason_daily(day, repository_id, reason, calls)
                    SELECT day, repository_id, 'unknown', SUM(background_calls) FROM activity_daily
                    WHERE kind = 'call' AND tool = 'get_status' AND background_calls > 0 GROUP BY day, repository_id;
                    """, transaction);
                reasons.ExecuteNonQuery();
            }
        }
        using (var background = Command("""
            CREATE TABLE IF NOT EXISTS activity_background_hourly (
                at_ticks INTEGER NOT NULL, repository_id TEXT NOT NULL, session_id TEXT NOT NULL, role TEXT NOT NULL, tool TEXT NOT NULL,
                calls INTEGER NOT NULL, request_bytes INTEGER NOT NULL, reply_bytes INTEGER NOT NULL, duration_ms REAL NOT NULL,
                request_tokens INTEGER NOT NULL, reply_tokens INTEGER NOT NULL, request_samples INTEGER NOT NULL, reply_samples INTEGER NOT NULL,
                measured_tokens INTEGER NOT NULL, measured_calls INTEGER NOT NULL,
                PRIMARY KEY (at_ticks, repository_id, session_id, role, tool)
            );
            """, transaction)) background.ExecuteNonQuery();
        // A session's own last call, however many of a watcher's rows came after it: walking those through ix_activity_log_session_call
        // measured about 75 ms per session over a day of polling. This holds only the rows it is for, so polling adds nothing to it.
        using (var foreground = Command("CREATE INDEX IF NOT EXISTS ix_activity_log_session_foreground ON activity_log(repository_id, session_id, at_ticks DESC) WHERE kind = 'call' AND ok = 1 AND background_call = 0;", transaction))
            foreground.ExecuteNonQuery();
        using (var verifiedCall = Command("CREATE INDEX IF NOT EXISTS ix_activity_log_mcp_verified ON activity_log(repository_id, session_id, at_ticks) WHERE kind='call' AND ok=1 AND background_call=0 AND call_origin='mcp' AND tool<>'session_open';", transaction))
            verifiedCall.ExecuteNonQuery();
        using (var capabilities = Command("CREATE INDEX IF NOT EXISTS ix_activity_log_chat_capability ON activity_log(repository_id, session_id, tool, at_ticks DESC) WHERE kind='call' AND ok=1 AND background_call=0 AND call_origin='mcp' AND tool IN ('check_inbox','record_decision','event_wait');", transaction))
            capabilities.ExecuteNonQuery();
        void AddColumns(string table, IEnumerable<(string Column, string Type)> additions)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var columns = Command($"SELECT name FROM pragma_table_info('{table}');", transaction))
            using (var reader = columns.ExecuteReader())
                while (reader.Read()) existing.Add(reader.GetString(0));
            foreach (var (column, type) in additions.Where(late => !existing.Contains(late.Column)))
            {
                // The names are code constants, never caller input.
                using var alter = Command($"ALTER TABLE {table} ADD COLUMN {column} {type};", transaction);
                alter.ExecuteNonQuery();
            }
        }
    }

    private ActivityOptions _activityOptions = new();
    // Telemetry has its own connection and lock, so it never holds the grain writer's gate; under WAL the two writers wait on each other
    // only for SQLite's write lock, inside busy_timeout, and counter reads never wait on either.
    private SqliteConnection? _activityConnection;
    private readonly SemaphoreSlim _activityGate = new(1, 1);
    private Channel<ActivityEvent>? _activity;
    private readonly SemaphoreSlim _activityDrain = new(1, 1);
    private readonly CancellationTokenSource _activityStop = new();
    private Task _activityWriter = Task.CompletedTask;
    private DateTimeOffset _lastRollup = DateTimeOffset.MinValue;
    private long _droppedActivity;
    private long _activityWriterFaults;

    /// <summary>
    /// The shared token counter, set by the host when <c>Relay:Tokens:Enabled</c> is on. The writer uses it to count the texts a call event
    /// carries before writing it; without it those texts are dropped uncounted.
    /// </summary>
    public ITokenCounter? TokenCounter { get; set; }

    /// <summary>Unexpected writer failures this process survived.</summary>
    public long ActivityWriterFaults => Interlocked.Read(ref _activityWriterFaults);

    /// <summary>Events dropped by this process because the queue was full or a batch could not be written.</summary>
    public long DroppedActivityEvents => Interlocked.Read(ref _droppedActivity);

    private void StartActivity(ActivityOptions options)
    {
        _activityOptions = options;
        _activityConnection = new SqliteConnection(ConnectionString(DatabasePath));
        _activityConnection.Open();
        using (var pragmas = ActivityCommand("PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;"))
            pragmas.ExecuteNonQuery();
        if (!options.Enabled) return;
        // Roll up once at startup, since a hub restarted more often than daily would otherwise never reach the daily rollup.
        _lastRollup = options.Clock.GetUtcNow();
        try { RollUpActivityAsync(_lastRollup).GetAwaiter().GetResult(); }
        catch (SqliteException) { }
        _activity = Channel.CreateBounded<ActivityEvent>(new BoundedChannelOptions(Math.Max(1, options.QueueCapacity)) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });
        _activityWriter = Task.Run(WriteActivityAsync);
    }

    /// <summary>Queues one event. Never blocks and never throws: when the queue is full the event is dropped and counted.</summary>
    public void Record(ActivityEvent activity)
    {
        if (_activity is not { } channel || activity is null) { if (activity is not null) TokenTextBudget.Shared.Release(activity); return; }
        if (!channel.Writer.TryWrite(activity)) { Interlocked.Increment(ref _droppedActivity); TokenTextBudget.Shared.Release(activity); }
    }

    /// <summary>Writes every event queued before this call. Snapshots and tests use it; the background writer does the same each second.</summary>
    public Task FlushActivityAsync(CancellationToken cancellationToken = default) => DrainActivityAsync(cancellationToken);

    private async Task WriteActivityAsync()
    {
        var reader = _activity!.Reader;
        while (await reader.WaitToReadAsync())
        {
            try
            {
                // Collect for one batch interval; shutdown skips the wait and drains at once.
                try { await Task.Delay(_activityOptions.BatchInterval, _activityOptions.Clock, _activityStop.Token); }
                catch (OperationCanceledException) { }
                await DrainActivityAsync(CancellationToken.None);
                await RollUpIfDueAsync();
            }
            catch (Exception exception)
            {
                // Telemetry never takes the hub down, and one unexpected failure must not end the writer: report it and keep going.
                Interlocked.Increment(ref _activityWriterFaults);
                Console.Error.WriteLine("CoCern activity writer failed and continues: " + exception.GetType().Name);
                if (_activityStop.IsCancellationRequested) return;
            }
        }
    }

    private async Task DrainActivityAsync(CancellationToken cancellationToken)
    {
        if (_activity is not { } channel) return;
        await _activityDrain.WaitAsync(cancellationToken);
        try
        {
            var batch = new List<ActivityEvent>(RelayLimits.ActivityBatchSize);
            while (true)
            {
                batch.Clear();
                while (batch.Count < RelayLimits.ActivityBatchSize && channel.Reader.TryRead(out var item)) batch.Add(item);
                if (batch.Count == 0) return;
                // Token counts are taken here, off every call's path and outside the telemetry lock.
                var rows = TokenCounter is { } tokens ? batch.SelectMany(item => TokenMeter.Measure(item, tokens)).ToList() : batch;
                // Without a counter the texts are dropped uncounted, and their room is given back.
                if (TokenCounter is null) foreach (var item in batch) TokenTextBudget.Shared.Release(item);
                try { await InsertActivityAsync(rows); }
                catch (Exception exception) when (exception is SqliteException or ObjectDisposedException or InvalidOperationException) { Interlocked.Add(ref _droppedActivity, rows.Count); }
            }
        }
        finally { _activityDrain.Release(); }
    }

    private async Task InsertActivityAsync(List<ActivityEvent> batch)
    {
        await _activityGate.WaitAsync();
        try
        {
            var connection = _activityConnection ?? throw new ObjectDisposedException(nameof(SqliteStore));
            using var transaction = connection.BeginTransaction(deferred: false);
            using var insert = ActivityCommand("""
                INSERT INTO activity_log(at_ticks, kind, repository_id, session_id, role, tool, ok, code, request_bytes, reply_bytes, duration_ms,
                    input_tokens, output_tokens, request_id, target, content_hash, workflow_state, offer_target, request_tokens, reply_tokens, background_call, call_origin, watcher_read_reason)
                VALUES ($at, $kind, $repository, $session, $role, $tool, $ok, $code, $requestBytes, $replyBytes, $duration,
                    $input, $output, $request, $target, $hash, $state, $offer, $requestTokens, $replyTokens, $background, $origin, $reason);
                """, transaction);
            string[] names = ["$at", "$kind", "$repository", "$session", "$role", "$tool", "$ok", "$code", "$requestBytes", "$replyBytes", "$duration", "$input", "$output", "$request", "$target", "$hash", "$state", "$offer", "$requestTokens", "$replyTokens", "$background", "$origin", "$reason"];
            var parameters = names.Select(name => insert.Parameters.Add(new SqliteParameter { ParameterName = name })).ToArray();
            foreach (var item in batch)
            {
                object?[] values =
                [
                    item.Timestamp.UtcTicks, item.Kind, item.RepositoryId, item.SessionId, item.Role, item.Tool, item.Ok ? 1 : 0, item.Code,
                    item.RequestBytes, item.ReplyBytes, item.DurationMilliseconds, item.InputTokens, item.OutputTokens, item.RequestId, item.Target,
                    item.ContentHash, item.WorkflowState, item.OfferTarget, item.RequestTokens, item.ReplyTokens, item.BackgroundCall is { } background ? (background ? 1 : 0) : null, item.CallOrigin, item.WatcherReadReason
                ];
                for (var index = 0; index < values.Length; index++) parameters[index].Value = values[index] ?? DBNull.Value;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally { _activityGate.Release(); }
    }

    private async Task RollUpIfDueAsync()
    {
        var now = _activityOptions.Clock.GetUtcNow();
        if (now - _lastRollup < RollupInterval) return;
        _lastRollup = now;
        try { await RollUpActivityAsync(now); }
        catch (Exception exception) when (exception is SqliteException or ObjectDisposedException) { }
    }

    // Only read-only status traffic without semantic event metadata can leave the detailed log early. Manager reads can delimit turns,
    // inbox targets delimit reads, and reported usage/workflow/offer records remain under the ordinary retention policy.
    private const string EarlyBackground = """
        at_ticks < $backgroundCutoff AND kind = 'call' AND tool = 'get_status' AND ok = 1 AND code = 'Ok' AND background_call = 1
        AND COALESCE(role, '') <> 'manager' AND input_tokens IS NULL AND output_tokens IS NULL
        AND target IS NULL AND content_hash IS NULL AND workflow_state IS NULL AND offer_target IS NULL
        """;

    /// <summary>Rolls expired raw rows into traffic totals and bounded hourly status measurements, then deletes them, atomically.</summary>
    internal async Task<int> RollUpActivityAsync(DateTimeOffset now)
    {
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var cutoff = day.AddDays(-Math.Max(1, _activityOptions.RetentionDays)).UtcTicks;
        var backgroundCutoff = _activityOptions.BackgroundRetentionDays <= 0 ? 0L
            : day.AddDays(-Math.Max(1, _activityOptions.BackgroundRetentionDays)).UtcTicks;
        var expired = $"at_ticks < MAX($cutoff, $backgroundCutoff) AND (at_ticks < $cutoff OR ({EarlyBackground}))";
        await _activityGate.WaitAsync();
        try
        {
            var connection = _activityConnection ?? throw new ObjectDisposedException(nameof(SqliteStore));
            using var transaction = connection.BeginTransaction(deferred: false);
            SqliteCommand RetentionCommand(string sql)
            {
                var command = ActivityCommand(sql, transaction);
                command.Parameters.AddWithValue("$cutoff", cutoff);
                command.Parameters.AddWithValue("$backgroundCutoff", backgroundCutoff);
                return command;
            }
            // Hourly session measurements retain weighted token/context/outlier analytics without keeping every status row or index entry.
            // Their lifetime is the ordinary raw retention period; permanent day-level byte/origin totals remain in the existing tables.
            using (var hourly = RetentionCommand($"""
                INSERT INTO activity_background_hourly(at_ticks, repository_id, session_id, role, tool, calls, request_bytes, reply_bytes, duration_ms,
                    request_tokens, reply_tokens, request_samples, reply_samples, measured_tokens, measured_calls)
                SELECT at_ticks / 36000000000 * 36000000000, repository_id, COALESCE(session_id, ''), COALESCE(role, ''), tool,
                    COUNT(*), SUM(request_bytes), SUM(reply_bytes), SUM(duration_ms), COALESCE(SUM(request_tokens), 0), COALESCE(SUM(reply_tokens), 0),
                    COUNT(request_tokens), COUNT(reply_tokens),
                    SUM(CASE WHEN request_tokens IS NOT NULL AND reply_tokens IS NOT NULL THEN request_tokens + reply_tokens ELSE 0 END),
                    SUM(request_tokens IS NOT NULL AND reply_tokens IS NOT NULL)
                FROM activity_log WHERE {EarlyBackground} AND at_ticks >= $cutoff
                GROUP BY 1, 2, 3, 4, 5
                ON CONFLICT(at_ticks, repository_id, session_id, role, tool) DO UPDATE SET
                    calls = calls + excluded.calls, request_bytes = request_bytes + excluded.request_bytes,
                    reply_bytes = reply_bytes + excluded.reply_bytes, duration_ms = duration_ms + excluded.duration_ms,
                    request_tokens = request_tokens + excluded.request_tokens, reply_tokens = reply_tokens + excluded.reply_tokens,
                    request_samples = request_samples + excluded.request_samples, reply_samples = reply_samples + excluded.reply_samples,
                    measured_tokens = measured_tokens + excluded.measured_tokens, measured_calls = measured_calls + excluded.measured_calls;
                """)) hourly.ExecuteNonQuery();
            using (var rollup = RetentionCommand($"""
                INSERT INTO activity_daily(day, repository_id, kind, role, tool, calls, errors, request_bytes, reply_bytes, duration_ms, input_tokens, output_tokens,
                    model_calls, background_calls, model_request_bytes, background_request_bytes, model_reply_bytes, background_reply_bytes)
                SELECT date((at_ticks - {UnixEpochTicks}) / 10000000, 'unixepoch'), repository_id, kind, COALESCE(role, ''), COALESCE(tool, ''),
                       COUNT(*), SUM(1 - ok), SUM(request_bytes), SUM(reply_bytes), SUM(duration_ms), COALESCE(SUM(input_tokens), 0), COALESCE(SUM(output_tokens), 0),
                       SUM(CASE WHEN background_call = 0 THEN 1 ELSE 0 END), SUM(CASE WHEN background_call = 1 THEN 1 ELSE 0 END),
                       SUM(CASE WHEN background_call = 0 THEN request_bytes ELSE 0 END), SUM(CASE WHEN background_call = 1 THEN request_bytes ELSE 0 END),
                       SUM(CASE WHEN background_call = 0 THEN reply_bytes ELSE 0 END), SUM(CASE WHEN background_call = 1 THEN reply_bytes ELSE 0 END)
                FROM activity_log WHERE {expired}
                GROUP BY 1, 2, 3, 4, 5
                ON CONFLICT(day, repository_id, kind, role, tool) DO UPDATE SET
                    calls = calls + excluded.calls, errors = errors + excluded.errors, request_bytes = request_bytes + excluded.request_bytes,
                    reply_bytes = reply_bytes + excluded.reply_bytes, duration_ms = duration_ms + excluded.duration_ms,
                    input_tokens = input_tokens + excluded.input_tokens, output_tokens = output_tokens + excluded.output_tokens,
                    model_calls = model_calls + excluded.model_calls, background_calls = background_calls + excluded.background_calls,
                    model_request_bytes = model_request_bytes + excluded.model_request_bytes, background_request_bytes = background_request_bytes + excluded.background_request_bytes,
                    model_reply_bytes = model_reply_bytes + excluded.model_reply_bytes, background_reply_bytes = background_reply_bytes + excluded.background_reply_bytes;
                """))
            {
                rollup.ExecuteNonQuery();
            }
            using (var origins = RetentionCommand($"""
                INSERT INTO activity_origin_daily(day, repository_id, tool, call_origin, calls, request_bytes, reply_bytes)
                SELECT date((at_ticks - {UnixEpochTicks}) / 10000000, 'unixepoch'), repository_id, COALESCE(tool, ''), COALESCE(call_origin, 'unknown'),
                       COUNT(*), SUM(request_bytes), SUM(reply_bytes)
                FROM activity_log WHERE {expired} AND kind = 'call'
                GROUP BY 1, 2, 3, 4
                ON CONFLICT(day, repository_id, tool, call_origin) DO UPDATE SET
                    calls = calls + excluded.calls, request_bytes = request_bytes + excluded.request_bytes, reply_bytes = reply_bytes + excluded.reply_bytes;
                """))
            {
                origins.ExecuteNonQuery();
            }
            using (var reasons = RetentionCommand($"""
                INSERT INTO activity_watcher_reason_daily(day, repository_id, reason, calls)
                SELECT date((at_ticks - {UnixEpochTicks}) / 10000000, 'unixepoch'), repository_id, COALESCE(watcher_read_reason, 'unknown'), COUNT(*)
                FROM activity_log WHERE {expired} AND kind = 'call' AND tool = 'get_status' AND background_call = 1
                GROUP BY 1, 2, 3
                ON CONFLICT(day, repository_id, reason) DO UPDATE SET calls = calls + excluded.calls;
                """)) reasons.ExecuteNonQuery();
            int deleted;
            using (var delete = RetentionCommand($"DELETE FROM activity_log WHERE {expired};"))
            {
                deleted = delete.ExecuteNonQuery();
            }
            using (var prune = RetentionCommand("DELETE FROM activity_background_hourly WHERE at_ticks < $cutoff;")) prune.ExecuteNonQuery();
            transaction.Commit();
            return deleted;
        }
        finally { _activityGate.Release(); }
    }

    private const long UnixEpochTicks = 621_355_968_000_000_000;

    /// <summary>The hub-side counters for one repository over [from, to). Definitions are in docs/reference.md#activity.</summary>
    public async Task<ActivityCounters> ReadActivityCountersAsync(string repositoryId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(repositoryId);
        await _activityGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_activityConnection is null, this);
            SqliteCommand Query(string sql)
            {
                var command = ActivityCommand(sql);
                command.Parameters.AddWithValue("$repository", repositoryId);
                command.Parameters.AddWithValue("$from", from.UtcTicks);
                command.Parameters.AddWithValue("$to", to.UtcTicks);
                return command;
            }
            long Scalar(string sql) { using var command = Query(sql); return Convert.ToInt64(command.ExecuteScalar() ?? 0L); }
            const string Window = "repository_id = $repository AND at_ticks >= $from AND at_ticks < $to";

            long calls, wakes, offers;
            using (var totals = Query($"""
                SELECT COALESCE(SUM(kind = 'call'), 0), COALESCE(SUM(kind = 'wake'), 0), COALESCE(SUM(offer_target IS NOT NULL), 0)
                FROM activity_log WHERE {Window};
                """))
            using (var reader = totals.ExecuteReader())
            {
                reader.Read();
                calls = reader.GetInt64(0); wakes = reader.GetInt64(1); offers = reader.GetInt64(2);
            }
            // Quiet status reads carry none of the event metadata used below. Their count survives early retention at hour precision;
            // at least the current and previous UTC day remain raw, so live 24-hour windows retain exact event-time boundaries.
            calls += Scalar($"SELECT COALESCE(SUM(calls), 0) FROM activity_background_hourly WHERE {Window};");

            // A burst is one session's calls with no gap of ActivityTurnGapSeconds or more. Manager turns count bursts of a manager's
            // calls; inbox reads count bursts of a session's first-page reads, so one adapter wait polling every 2 seconds is one read.
            long Bursts(string filter)
            {
                var gap = TimeSpan.FromSeconds(RelayLimits.ActivityTurnGapSeconds).Ticks;
                // Only the preceding gap can join a call in this window to an earlier burst.
                using var command = Query($"""
                    SELECT COUNT(*) FROM (
                        SELECT at_ticks, LAG(at_ticks) OVER (PARTITION BY session_id ORDER BY at_ticks, id) AS previous
                        FROM activity_log
                        WHERE repository_id = $repository AND kind = 'call' AND session_id IS NOT NULL AND at_ticks >= $scanFrom AND at_ticks < $to AND {filter})
                    WHERE at_ticks >= $from AND (previous IS NULL OR at_ticks - previous >= $gap);
                    """);
                command.Parameters.AddWithValue("$gap", gap);
                command.Parameters.AddWithValue("$scanFrom", Math.Max(0, from.UtcTicks - gap));
                return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
            }
            var inboxReads = Bursts("ok = 1 AND target LIKE 'inbox:%'");
            var managerTurns = Bursts("role = 'manager'");

            // A retried request replays its reply and is recorded again; count its reported tokens once.
            long input, output;
            using (var tokens = Query($"""
                SELECT COALESCE(SUM(i), 0), COALESCE(SUM(o), 0) FROM (
                    SELECT MAX(input_tokens) AS i, MAX(output_tokens) AS o FROM activity_log
                    WHERE {Window} AND (input_tokens IS NOT NULL OR output_tokens IS NOT NULL)
                    GROUP BY session_id, tool, COALESCE(request_id, CAST(id AS TEXT)));
                """))
            using (var reader = tokens.ExecuteReader())
            {
                reader.Read();
                input = reader.GetInt64(0); output = reader.GetInt64(1);
            }

            var duplicates = Scalar("""
                SELECT COUNT(*) FROM (
                    SELECT at_ticks, content_hash, request_id,
                           LAG(content_hash) OVER w AS previous_hash, LAG(request_id) OVER w AS previous_request
                    FROM activity_log
                    WHERE repository_id = $repository AND kind = 'call' AND ok = 1 AND content_hash IS NOT NULL AND target IS NOT NULL AND at_ticks < $to
                    WINDOW w AS (PARTITION BY target ORDER BY at_ticks, id))
                WHERE at_ticks >= $from AND content_hash = previous_hash AND request_id IS NOT previous_request;
                """);


            var (closures, medianSeconds) = Closures(Query($"""
                SELECT target, at_ticks, workflow_state FROM activity_log
                WHERE repository_id = $repository AND kind = 'call' AND tool = '{RelayTools.TaskUpdate}' AND ok = 1 AND workflow_state IS NOT NULL AND target IS NOT NULL AND at_ticks < $to
                ORDER BY target, at_ticks, id;
                """), from.UtcTicks);

            var blocked = BlockedOffers(Query($"""
                SELECT session_id, tool, ok, target, workflow_state, offer_target FROM activity_log
                WHERE {Window} AND kind = 'call'
                  AND (offer_target IS NOT NULL OR (target IS NOT NULL AND tool IN ('{RelayTools.TaskClaim}', '{RelayTools.TaskUpdate}')))
                ORDER BY at_ticks, id;
                """));

            return new()
            {
                Calls = calls, InputTokens = input, OutputTokens = output, InboxReads = inboxReads, Wakes = wakes, OffersMade = offers,
                OffersEndedBlocked = blocked, DuplicateStatusWrites = duplicates, ManagerTurns = managerTurns, Closures = closures,
                ManagerTurnsPerClosure = closures == 0 ? null : (double)managerTurns / closures, MedianSecondsToAcceptedResult = medianSeconds,
                DroppedEvents = DroppedActivityEvents
            };
        }
        finally { _activityGate.Release(); }
    }

    /// <summary>A closure is a task's workflow becoming completed; its time to accepted result runs from the first logged ready since the previous closure.</summary>
    private static (long Closures, double? MedianSeconds) Closures(SqliteCommand command, long from)
    {
        using (command)
        using (var reader = command.ExecuteReader())
        {
            long closures = 0;
            var durations = new List<double>();
            string? target = null;
            string? previousState = null;
            long? readyAt = null;
            while (reader.Read())
            {
                var rowTarget = reader.GetString(0);
                var at = reader.GetInt64(1);
                var state = reader.GetString(2);
                if (rowTarget != target) { target = rowTarget; previousState = null; readyAt = null; }
                if (state == "ready") readyAt ??= at;
                if (state == "completed" && previousState != "completed")
                {
                    if (at >= from)
                    {
                        closures++;
                        if (readyAt is { } start) durations.Add(TimeSpan.FromTicks(at - start).TotalSeconds);
                    }
                    readyAt = null;
                }
                previousState = state;
            }
            if (durations.Count == 0) return (closures, null);
            durations.Sort();
            var middle = durations.Count / 2;
            return (closures, durations.Count % 2 == 1 ? durations[middle] : (durations[middle - 1] + durations[middle]) / 2);
        }
    }

    /// <summary>
    /// An offer of task X to session S ends blocked when S's next claim of X fails, or X's workflow is set to blocked before S claims it or it
    /// completes. Offers not yet resolved are not counted.
    /// </summary>
    private static long BlockedOffers(SqliteCommand command)
    {
        using (command)
        using (var reader = command.ExecuteReader())
        {
            long blocked = 0;
            var pending = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var session = reader.IsDBNull(0) ? null : reader.GetString(0);
                var tool = reader.IsDBNull(1) ? null : reader.GetString(1);
                var ok = reader.GetInt64(2) == 1;
                var target = reader.IsDBNull(3) ? null : reader.GetString(3);
                var state = reader.IsDBNull(4) ? null : reader.GetString(4);
                var offer = reader.IsDBNull(5) ? null : reader.GetString(5);
                if (target is not null && pending.TryGetValue(target, out var offered))
                {
                    if (tool == RelayTools.TaskClaim)
                    {
                        var resolved = offered.RemoveAll(candidate => candidate == session);
                        if (!ok) blocked += resolved;
                    }
                    else if (ok && state == "blocked") { blocked += offered.Count; offered.Clear(); }
                    else if (ok && state == "completed") offered.Clear();
                }
                if (offer is not null)
                {
                    if (!pending.TryGetValue(offer, out var list)) pending[offer] = list = [];
                    list.Add(session);
                }
            }
            return blocked;
        }
    }

    private SqliteCommand ActivityCommand(string sql, SqliteTransaction? transaction = null)
    {
        var command = (_activityConnection ?? throw new ObjectDisposedException(nameof(SqliteStore))).CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    /// <summary>Drains queued events, then closes the telemetry connection. Safe to call more than once.</summary>
    private void StopActivity()
    {
        if (_activity is { } channel && channel.Writer.TryComplete())
        {
            _activityStop.Cancel();
            try { _activityWriter.Wait(TimeSpan.FromSeconds(RelayLimits.ActivityStopWaitSeconds)); }
            catch (AggregateException) { }
        }
        _activityGate.Wait();
        try { _activityConnection?.Dispose(); _activityConnection = null; }
        finally { _activityGate.Release(); }
    }
}
