namespace CoCern.Analytics;

// Only fixed projections of the existing repository-scoped snapshot are exposed to the dashboard.
// Display examples are identifiers and recorded outcomes. Never read the text of messages or reports.
internal static class InvestigationQueries
{
    public const string Failures = """
        WITH events AS (
            SELECT coalesce(tool, 'Tool') || ' · ' || coalesce(nullif(code, ''), 'unknown') AS cause,
                   board_id, task_id, duration_ms, at_ticks
            FROM tool_calls
            WHERE repository_id = $repository AND at_ticks >= $from AND at_ticks < $now AND NOT ok
              AND background_call IS NOT TRUE
            UNION ALL
            SELECT 'Blocker report · ' || code, board_id, task_id, NULL, at_ticks
            FROM activity
            WHERE repository_id = $repository AND at_ticks >= $from AND at_ticks < $now AND kind = 'task_blocker'
            UNION ALL
            SELECT 'Action · ' || outcome, board_id, task_id, NULL, at_ticks
            FROM action_reports
            WHERE repository_id = $repository AND at_ticks >= $from AND at_ticks < $now
              AND outcome IN ('failed', 'abandoned'))
        SELECT left(cause, 120) AS "Observed failure", count(*) AS "Occurrences",
               count(DISTINCT (board_id, task_id)) FILTER (WHERE task_id IS NOT NULL) AS "Tasks",
               round(sum(duration_ms) / 1000.0, 2) AS "Failed call seconds",
               count(duration_ms) AS "Timed calls",
               strftime(cocern_at(max(at_ticks)), '%Y-%m-%d %H:%M') AS "Latest UTC",
               left(arg_max(board_id || '/' || task_id, at_ticks), 120) AS "Example task"
        FROM events GROUP BY cause
        ORDER BY count(*) DESC, sum(duration_ms) DESC NULLS LAST, cause
        LIMIT 15
        """;

    // A duplicate follows an identical failure by the same worker within the selected window.
    // A checkpoint is considered once per run of failed calls, at the first failure meeting both thresholds.
    public const string Replay = """
        WITH calls AS (
            SELECT board_id, task_id, session_id, tool, code, id, at_ticks, ok,
                   count(*) FILTER (WHERE ok) OVER w AS run_id,
                   lag(at_ticks) OVER w AS prior_at, lag(ok) OVER w AS prior_ok,
                   lag(tool) OVER w AS prior_tool, lag(code) OVER w AS prior_code
            FROM tool_calls
            WHERE repository_id = $repository AND at_ticks >= $from AND at_ticks < $now
              AND background_call IS NOT TRUE AND task_id IS NOT NULL AND session_id IS NOT NULL
              AND tool NOT IN ('check_inbox', 'event_wait', 'get_status', 'claim_renew')
            WINDOW w AS (PARTITION BY board_id, task_id, session_id ORDER BY at_ticks, id ROWS UNBOUNDED PRECEDING)),
        failures AS (
            SELECT *, row_number() OVER w AS failures_so_far, min(at_ticks) OVER w AS first_failure
            FROM calls WHERE NOT ok
            WINDOW w AS (PARTITION BY board_id, task_id, session_id, run_id ORDER BY at_ticks, id)),
        signals AS (
            SELECT 'Group repeated alert' AS rule, board_id, task_id, at_ticks, tool, code FROM failures
            WHERE NOT prior_ok AND prior_tool = tool AND prior_code = code AND at_ticks - prior_at <= $repeat_ticks
            UNION ALL
            SELECT 'Suggest checkpoint', board_id, task_id, at_ticks, tool, code FROM failures
            WHERE failures_so_far >= $failures AND at_ticks - first_failure >= $stall_ticks
            QUALIFY row_number() OVER (PARTITION BY board_id, task_id, session_id, run_id ORDER BY at_ticks, id) = 1),
        examples AS (
            SELECT rule, board_id, task_id, at_ticks, tool, code,
                   count(*) OVER (PARTITION BY rule) AS hits,
                   count(DISTINCT (board_id, task_id)) OVER (PARTITION BY rule) AS tasks,
                   row_number() OVER (PARTITION BY rule ORDER BY at_ticks DESC, board_id, task_id) AS ordinal
            FROM signals)
        SELECT r.rule AS "Candidate action", coalesce(e.hits, 0) AS "Signals", coalesce(e.tasks, 0) AS "Tasks",
               (SELECT count(*) FROM failures) AS "Failures examined",
               left(e.board_id || '/' || e.task_id, 120) AS "Example task",
               strftime(cocern_at(e.at_ticks), '%Y-%m-%d %H:%M') AS "Example UTC",
               left(e.tool || ' · ' || coalesce(e.code, 'unknown'), 120) AS "Trigger"
        FROM (VALUES ('Group repeated alert'), ('Suggest checkpoint')) r(rule)
        LEFT JOIN examples e ON e.rule = r.rule AND e.ordinal <= 3
        ORDER BY r.rule, e.ordinal
        """;

    // A generation is an interval between two observed complete acquisitions. A retry of a claim
    // can repeat a pickup record, so collapse identical generations before computing the next one.
    public const string Compare = $"""
        WITH {NamedQueries.UsageReports},
        choices AS (
            SELECT * FROM (VALUES ('A', $board_a, $task_a, $generation_a), ('B', $board_b, $task_b, $generation_b))
                v(side, board_id, task_id, generation)),
        pickups AS (
            SELECT board_id, task_id, try_cast(substr(code, 8) AS BIGINT) AS generation, min(at_ticks) AS picked
            FROM activity WHERE repository_id = $repository AND at_ticks < $now
                AND kind = 'pickup_context' AND starts_with(code, 'pickup:')
            GROUP BY board_id, task_id, code),
        spans AS (
            SELECT *, lead(picked, 1, $now) OVER (PARTITION BY board_id, task_id ORDER BY picked, generation) AS until_at
            FROM pickups),
        selected AS (
            SELECT c.*, greatest($from, coalesce(p.picked, $from)) AS first_at, coalesce(p.until_at, $now) AS last_at,
                   t.task_id IS NOT NULL AS known, p.picked
            FROM choices c LEFT JOIN spans p USING (board_id, task_id, generation)
            LEFT JOIN tasks t ON t.repository_id = $repository AND t.board_id = c.board_id AND t.task_id = c.task_id),
        periods AS (
            SELECT * FROM selected WHERE known AND (generation = 0 OR picked IS NOT NULL) AND first_at < last_at),
        observed AS (
            SELECT w.side, c.* FROM periods w JOIN tool_calls c USING (board_id, task_id)
            WHERE c.repository_id = $repository AND c.at_ticks >= w.first_at AND c.at_ticks < w.last_at),
        measures AS (
            SELECT side, count(*) AS calls, count(*) FILTER (WHERE NOT ok) AS failures,
                   round((max(at_ticks) - min(at_ticks)) / 600000000.0, 2) AS elapsed,
                   count(request_tokens + reply_tokens) AS measured,
                   sum(request_tokens + reply_tokens) AS relay,
                   count(DISTINCT session_id) AS workers
            FROM observed GROUP BY side),
        workflow AS (
            SELECT side, at_ticks, id, workflow_state, lag(workflow_state) OVER w AS prior_state
            FROM observed WHERE ok AND tool = 'task_update' AND workflow_state IS NOT NULL
            WINDOW w AS (PARTITION BY side ORDER BY at_ticks, id)),
        transitions AS (
            SELECT *, lead(at_ticks) OVER (PARTITION BY side ORDER BY at_ticks, id) AS next_at
            FROM workflow WHERE prior_state IS DISTINCT FROM workflow_state),
        progress AS (
            SELECT side, first(workflow_state ORDER BY at_ticks DESC, id DESC) AS latest,
                   count(*) FILTER (WHERE prior_state = 'completed' AND workflow_state <> 'completed') AS reopened,
                   round(sum(next_at - at_ticks) FILTER (WHERE workflow_state = 'blocked') / 600000000.0, 2) AS blocked
            FROM transitions GROUP BY side),
        usage_by_side AS (
            SELECT w.side, sum(r.tokens) AS tokens FROM periods w JOIN reports r USING (board_id, task_id)
            WHERE r.at_ticks >= w.first_at AND r.at_ticks < w.last_at GROUP BY w.side),
        actions AS (
            SELECT w.side, count(*) AS attempts, count(*) FILTER (WHERE a.outcome IN ('failed', 'abandoned')) AS failed
            FROM periods w JOIN action_reports a USING (board_id, task_id) WHERE a.repository_id = $repository
              AND a.at_ticks >= w.first_at AND a.at_ticks < w.last_at GROUP BY w.side),
        findings AS (
            SELECT w.side, count(f.key) FILTER (WHERE cocern_ticks(f.value ->> '$.recordedAt') BETWEEN w.first_at AND w.last_at - 1) AS found
            FROM periods w JOIN task_doc d ON d.repository_id = $repository AND d.board_id = w.board_id AND d.task_id = w.task_id
            LEFT JOIN LATERAL json_each(d.task -> '$.reviewFindings') f ON true
            GROUP BY w.side),
        generations AS (
            SELECT c.side, left(string_agg(p.generation::VARCHAR, ', ' ORDER BY p.generation DESC), 100) AS observed_claims
            FROM choices c JOIN spans p USING (board_id, task_id)
            WHERE p.until_at > $from GROUP BY c.side)
        SELECT s.side AS "Selection", CASE WHEN NOT s.known THEN 'Unknown task'
                   WHEN s.generation > 0 AND s.picked IS NULL THEN 'No retained pickup'
                   WHEN s.first_at >= s.last_at THEN 'Outside selected period'
                   WHEN m.calls IS NULL THEN 'No calls in period' ELSE 'Observed' END AS "History",
               p.latest AS "Last reported state", m.elapsed AS "First to last call (min)",
               m.calls AS "Tool calls", m.failures AS "Failed calls", m.workers AS "Chats",
               g.observed_claims AS "Available claim generations", m.relay AS "Measured relay tokens",
               m.measured AS "Calls with token counts", u.tokens AS "Reported model tokens", f.found AS "Review findings",
               p.blocked AS "Ended blocked minutes", p.reopened AS "Reopenings",
               a.attempts AS "Action reports", a.failed AS "Failed or abandoned actions"
        FROM selected s LEFT JOIN measures m USING (side) LEFT JOIN progress p USING (side)
        LEFT JOIN usage_by_side u USING (side) LEFT JOIN actions a USING (side)
        LEFT JOIN findings f USING (side) LEFT JOIN generations g USING (side) ORDER BY s.side
        """;
}
