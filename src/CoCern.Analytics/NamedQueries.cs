using System.Collections.Frozen;
using CoCern.Contracts;

namespace CoCern.Analytics;

/// <summary>
/// The fixed named queries, except <c>test_effort</c>, which reads a precomputed file instead (<see cref="TestEffortFile"/>). Every query returns the same columns: <c>key</c> (what the row measures), <c>cur</c> and <c>prev</c> (the
/// value in the current and the previous period), and <c>cur_n</c> and <c>prev_n</c> (how many rows each value was computed from).
/// Parameters: <c>$repository</c>; <c>$now</c>, <c>$from</c> and <c>$prev</c> in .NET ticks, so the current period is
/// [<c>$from</c>, <c>$now</c>) and the previous one [<c>$prev</c>, <c>$from</c>).
/// </summary>
public static class NamedQueries
{
    public const string TokensPerTask = AnalyticsQueryNames.TokensPerTask;
    public const string RelayTokens = AnalyticsQueryNames.RelayTokens;
    public const string UsageCoverage = AnalyticsQueryNames.UsageCoverage;
    public const string CallsPerTask = AnalyticsQueryNames.CallsPerTask;
    public const string MessagesPerTask = AnalyticsQueryNames.MessagesPerTask;
    public const string ContextByRole = AnalyticsQueryNames.ContextByRole;
    public const string BlockedTime = AnalyticsQueryNames.BlockedTime;
    public const string ClaimConflictsByResource = AnalyticsQueryNames.ClaimConflictsByResource;
    public const string NoisiestTools = AnalyticsQueryNames.NoisiestTools;
    public const string ManagerAssignmentLatency = AnalyticsQueryNames.ManagerAssignmentLatency;
    public const string QualityGuardrails = AnalyticsQueryNames.QualityGuardrails;
    public const string AttentionOutcomesByKind = AnalyticsQueryNames.AttentionOutcomesByKind;

    /// <summary>The columns every named query returns, in order.</summary>
    public static readonly IReadOnlyList<string> Columns = ["key", "cur", "prev", "cur_n", "prev_n"];

    private const string Window = "repository_id = $repository AND at_ticks >= $prev AND at_ticks < $now";

    // Canonical successful identity/time across all retained raw history, BEFORE either comparison boundary. An original call
    // without usage still fixes the report time of its retry. Missing request IDs are separate from literal numeric IDs.
    internal const string UsageReports = """
        canonical_reports AS (
            SELECT board_id, task_id, min(at_ticks) AS at_ticks,
                   max(coalesce(input_tokens, 0) + coalesce(output_tokens, 0))
                       FILTER (WHERE input_tokens IS NOT NULL OR output_tokens IS NOT NULL) AS tokens
            FROM tool_calls
            WHERE repository_id = $repository AND at_ticks < $now AND ok AND task_id IS NOT NULL
            GROUP BY board_id, task_id, session_id, tool, request_id IS NULL, coalesce(request_id, CAST(id AS VARCHAR))),
        reports AS (
            SELECT *, at_ticks >= $from AS in_cur FROM canonical_reports WHERE at_ticks >= $prev AND tokens IS NOT NULL)
        """;

    private const string HistoryCoverage = """
        coverage AS (
            SELECT coalesce(bool_or(history_incomplete), false) AS incomplete,
                   coalesce(bool_or(has_current_board), false) AS has_current_board,
                   coalesce(max(current_blocked_tasks), 0) AS current_blocked_tasks
            FROM workflow_history_coverage WHERE repository_id = $repository)
        """;

    /// <summary>One summary row named 'all': the average of <c>v</c> per period over <c>source(in_cur, v)</c>.</summary>
    private static string Average(string source) => $"""
        SELECT 'all' AS key, avg(v) FILTER (WHERE in_cur) AS cur, avg(v) FILTER (WHERE NOT in_cur) AS prev,
               count(*) FILTER (WHERE in_cur) AS cur_n, count(*) FILTER (WHERE NOT in_cur) AS prev_n
        FROM {source}
        """;

    /// <summary>Workflow writes per task with the state before each, so changes can be found even across the window's start.</summary>
    private const string WorkflowStates = """
        states AS (
            SELECT board_id, task_id, id, at_ticks, workflow_state,
                   lag(workflow_state) OVER (PARTITION BY board_id, task_id ORDER BY at_ticks, id) AS before
            FROM tool_calls
            WHERE repository_id = $repository AND ok AND tool = 'task_update' AND workflow_state IS NOT NULL AND task_id IS NOT NULL AND at_ticks < $now)
        """;

    private static readonly FrozenDictionary<string, string> Queries = new Dictionary<string, string>
    {
        // Self-reported model usage, distinct from relay tokens; deduplication is bounded by retained raw history.
        [TokensPerTask] = $"""
            WITH {UsageReports},
            per_task AS (SELECT in_cur, sum(tokens) AS v FROM reports GROUP BY in_cur, board_id, task_id)
            {Average("per_task")}
            """,
        // Actual relay traffic includes retries and failures. A total requires BOTH hub token estimates; partial/unknown calls
        // contribute neither totals nor samples. Quiet background status measurements survive early rollup as weighted hourly totals.
        [RelayTokens] = $"""
            SELECT CASE WHEN background_call THEN 'background' WHEN NOT background_call THEN 'model-facing' ELSE 'unknown' END AS key,
                   (sum(measured_tokens) FILTER (WHERE at_ticks >= $from))::BIGINT AS cur, (sum(measured_tokens) FILTER (WHERE at_ticks < $from))::BIGINT AS prev,
                   coalesce(sum(measured_calls) FILTER (WHERE at_ticks >= $from), 0)::BIGINT AS cur_n, coalesce(sum(measured_calls) FILTER (WHERE at_ticks < $from), 0)::BIGINT AS prev_n
            FROM tool_measurements WHERE {Window} AND measured_calls > 0
            GROUP BY background_call ORDER BY coalesce(cur, 0) DESC, key
            """,
        // Percent of tasks touched by any call that have successful reported model usage in that period. Samples are the
        // eligible touched tasks, not token counts; reported zero is measured and an empty denominator stays unknown.
        [UsageCoverage] = $"""
            WITH {UsageReports},
            touched AS (SELECT DISTINCT at_ticks >= $from AS in_cur, board_id, task_id FROM tool_calls WHERE {Window} AND task_id IS NOT NULL),
            reported AS (SELECT DISTINCT in_cur, board_id, task_id FROM reports),
            measured AS (SELECT t.in_cur, r.task_id IS NOT NULL AS has_usage FROM touched t LEFT JOIN reported r USING (in_cur, board_id, task_id))
            SELECT 'all' AS key,
                   100.0 * count(*) FILTER (WHERE in_cur AND has_usage) / nullif(count(*) FILTER (WHERE in_cur), 0) AS cur,
                   100.0 * count(*) FILTER (WHERE NOT in_cur AND has_usage) / nullif(count(*) FILTER (WHERE NOT in_cur), 0) AS prev,
                   count(*) FILTER (WHERE in_cur) AS cur_n, count(*) FILTER (WHERE NOT in_cur) AS prev_n
            FROM measured
            """,
        // Tool calls naming a task, per task touched.
        [CallsPerTask] = $"""
            WITH per_task AS (
                SELECT at_ticks >= $from AS in_cur, count(*) AS v FROM tool_calls
                WHERE {Window} AND task_id IS NOT NULL GROUP BY in_cur, board_id, task_id)
            {Average("per_task")}
            """,
        // Task messages per task touched by a call or a message.
        [MessagesPerTask] = $"""
            WITH touched AS (
                SELECT DISTINCT at_ticks >= $from AS in_cur, board_id, task_id FROM tool_calls WHERE {Window} AND task_id IS NOT NULL
                UNION
                SELECT DISTINCT at_ticks >= $from, board_id, task_id FROM messages WHERE {Window}),
            counted AS (
                SELECT at_ticks >= $from AS in_cur, board_id, task_id, count(*) AS n FROM messages WHERE {Window} GROUP BY ALL),
            per_task AS (SELECT t.in_cur, coalesce(c.n, 0) AS v FROM touched t LEFT JOIN counted c USING (in_cur, board_id, task_id))
            {Average("per_task")}
            """,
        // Reply bytes (what enters an agent's context) per session, by role.
        [ContextByRole] = $"""
            WITH per_session AS (
                SELECT at_ticks >= $from AS in_cur, coalesce(role, '') AS role, session_id, sum(reply_bytes) AS v FROM tool_measurements
                WHERE {Window} AND session_id IS NOT NULL GROUP BY ALL)
            SELECT role AS key, avg(v) FILTER (WHERE in_cur) AS cur, avg(v) FILTER (WHERE NOT in_cur) AS prev,
                   count(*) FILTER (WHERE in_cur) AS cur_n, count(*) FILTER (WHERE NOT in_cur) AS prev_n
            FROM per_session GROUP BY role ORDER BY coalesce(cur, 0) DESC, key
            """,
        // 'all': hours a task stayed blocked, for spells that ended in the period; spells still open are left out.
        // 'open': current snapshot board count when available, otherwise retained-history count only when complete. Previous
        // count is unknown after history loss. workflow_history_coverage exposes why durations/counts may be incomplete.
        [BlockedTime] = $"""
            WITH {WorkflowStates}, {HistoryCoverage},
            changes AS (
                SELECT workflow_state, before, at_ticks, lead(at_ticks) OVER (PARTITION BY board_id, task_id ORDER BY at_ticks, id) AS ended
                FROM states WHERE before IS DISTINCT FROM workflow_state),
            spells AS (
                SELECT ended >= $from AS in_cur, (ended - at_ticks) / 36000000000.0 AS v FROM changes
                WHERE workflow_state = 'blocked' AND ended >= $prev AND (before IS NOT NULL OR NOT (SELECT incomplete FROM coverage))),
            blocked AS (SELECT at_ticks, ended FROM changes WHERE workflow_state = 'blocked'),
            open_counts AS (
                SELECT CASE WHEN has_current_board THEN current_blocked_tasks WHEN NOT incomplete THEN (SELECT count(*) FROM blocked WHERE ended IS NULL) END AS cur,
                       CASE WHEN NOT incomplete THEN (SELECT count(*) FROM blocked WHERE at_ticks < $from AND (ended IS NULL OR ended >= $from)) END AS prev
                FROM coverage)
            {Average("spells")}
            UNION ALL
            SELECT 'open', cur, prev, coalesce(cur, 0), coalesce(prev, 0) FROM open_counts
            """,
        // Refused claims per resource (see the claim_conflicts view).
        [ClaimConflictsByResource] = $"""
            SELECT resource_id AS key, count(*) FILTER (WHERE at_ticks >= $from) AS cur, count(*) FILTER (WHERE at_ticks < $from) AS prev,
                   count(*) FILTER (WHERE at_ticks >= $from) AS cur_n, count(*) FILTER (WHERE at_ticks < $from) AS prev_n
            FROM claim_conflicts WHERE {Window} GROUP BY resource_id ORDER BY cur DESC, key
            """,
        // Reply bytes and calls per tool and reported origin, including daily totals after raw retention.
        [AnalyticsQueryNames.ClaimConflictSequences] = """
            WITH attempts AS (
                SELECT id, at_ticks, session_id, target,
                       NOT ok AND code IN ('Busy', 'OwnerConflict') AND target IS NOT NULL AS refused
                FROM tool_calls
                WHERE repository_id = $repository AND tool IN ('task_claim', 'claim_acquire')
                  AND session_id IS NOT NULL AND at_ticks >= $prev - 6000000000 AND at_ticks < $now),
            steps AS (
                SELECT *, CASE WHEN refused AND lag(refused) OVER w AND target = lag(target) OVER w
                                       AND at_ticks - lag(at_ticks) OVER w <= 6000000000 THEN 0 ELSE 1 END AS new_run
                FROM attempts WINDOW w AS (PARTITION BY session_id ORDER BY at_ticks, id)),
            runs AS (
                SELECT *, sum(new_run) OVER (PARTITION BY session_id ORDER BY at_ticks, id ROWS UNBOUNDED PRECEDING) AS sequence_id
                FROM steps),
            counts AS (
                SELECT max(at_ticks) AS last_at, count(*) AS n FROM runs WHERE refused GROUP BY session_id, sequence_id
                HAVING min(at_ticks) >= $prev),
            bands AS (
                SELECT last_at, CASE WHEN n = 1 THEN 'One refusal' WHEN n = 2 THEN 'Two consecutive refusals'
                    ELSE 'Three or more consecutive refusals' END AS key FROM counts)
            SELECT key, count(*) FILTER (WHERE last_at >= $from) AS cur, count(*) FILTER (WHERE last_at < $from) AS prev,
                   count(*) FILTER (WHERE last_at >= $from) AS cur_n, count(*) FILTER (WHERE last_at < $from) AS prev_n
            FROM bands GROUP BY key ORDER BY key
            """,
        [AnalyticsQueryNames.BoardReadRuleFollowUp] = """
            WITH active AS (
                SELECT board_id, cocern_ticks(rule ->> '$.approvedAt') AS approval FROM (
                    SELECT board_id, doc -> '$.standing.lines."tip-board-reread"' AS rule FROM board_doc WHERE repository_id = $repository)
                WHERE rule ->> '$.text' = 'Read the board as changes since your last revision.'),
            events AS (
                SELECT a.board_id, a.approval, e.id, e.at_ticks, e.code, e.session_id
                FROM active a JOIN activity e ON e.target = a.board_id
                WHERE e.kind = 'board_read_rule' AND e.repository_id = $repository AND e.session_id IS NOT NULL
                  AND e.at_ticks >= a.approval - ($from - $prev) AND e.at_ticks < $now),
            deliveries AS (
                SELECT board_id, session_id, min(at_ticks) AS delivered, arg_min(split_part(code, ':', 2), at_ticks) AS revision
                FROM events WHERE starts_with(code, 'delivered:') AND at_ticks >= approval GROUP BY ALL),
            samples AS (
                SELECT e.*, d.revision, at_ticks >= approval AS after_rule
                FROM events e LEFT JOIN deliveries d USING (board_id, session_id)
                WHERE code IN ('full', 'delta_or_unchanged') AND (at_ticks < approval OR (at_ticks >= d.delivered AND at_ticks >= $from))),
            windows AS (
                SELECT *, count(*) FILTER (WHERE code = 'full') OVER (PARTITION BY board_id, session_id, after_rule
                    ORDER BY at_ticks RANGE BETWEEN 36000000000 PRECEDING AND CURRENT ROW) AS full_reads
                FROM samples),
            cohorts AS (
                SELECT board_id, session_id, after_rule, revision, min(at_ticks) FILTER (WHERE full_reads >= 3) AS repeated_at
                FROM windows GROUP BY board_id, session_id, after_rule, revision),
            examples AS (
                SELECT board_id, session_id, after_rule, revision, repeated_at FROM cohorts WHERE repeated_at IS NOT NULL
                QUALIFY row_number() OVER (PARTITION BY board_id ORDER BY after_rule DESC, repeated_at DESC, session_id) = 1),
            counts AS (
                SELECT board_id, count(*) FILTER (WHERE after_rule AND repeated_at IS NOT NULL) AS cur,
                    count(*) FILTER (WHERE NOT after_rule AND repeated_at IS NOT NULL) AS prev,
                    count(*) FILTER (WHERE after_rule) AS cur_n, count(*) FILTER (WHERE NOT after_rule) AS prev_n
                FROM cohorts GROUP BY board_id)
            SELECT a.board_id || ' · approved ' || strftime(cocern_at(a.approval), '%Y-%m-%d %H:%M UTC')
                     || CASE WHEN NOT EXISTS (SELECT 1 FROM deliveries d WHERE d.board_id = a.board_id) THEN ' · Awaiting use (no retained delivery)'
                         WHEN coalesce(c.cur_n, 0) = 0 THEN ' · Delivered; awaiting a board read' ELSE '' END
                     || coalesce(' · Example ' || CASE WHEN x.after_rule THEN 'after revision ' || x.revision ELSE 'before approval' END || ' · ' || x.session_id
                         || ' · ' || strftime(cocern_at(x.repeated_at), '%Y-%m-%d %H:%M UTC'), '') AS key,
                   CASE WHEN c.cur_n > 0 THEN c.cur END AS cur, CASE WHEN c.prev_n > 0 THEN c.prev END AS prev,
                   coalesce(c.cur_n, 0) AS cur_n, coalesce(c.prev_n, 0) AS prev_n
            FROM active a LEFT JOIN counts c USING (board_id) LEFT JOIN examples x USING (board_id) ORDER BY a.board_id
            """,
        [AnalyticsQueryNames.DelegationEffectiveness] = OutcomeQueries.Delegation,
        [AnalyticsQueryNames.InstructionEffectiveness] = OutcomeQueries.Instructions,
        [AnalyticsQueryNames.PickupContext] = """
            WITH observed AS (
                SELECT id, at_ticks, session_id, target, board_id, code, reply_bytes
                FROM activity WHERE kind = 'pickup_context' AND repository_id = $repository
                  AND at_ticks >= $prev - 12000000000 AND at_ticks < $now),
            pickups AS (
                SELECT session_id, target, board_id, code AS generation, min(at_ticks) AS claimed_at
                FROM observed WHERE starts_with(code, 'pickup:') GROUP BY ALL),
            attributed AS (
                SELECT p.session_id, p.target, p.generation, p.claimed_at, d.code, d.reply_bytes
                FROM observed d JOIN pickups p ON d.session_id = p.session_id
                  AND d.at_ticks BETWEEN p.claimed_at - 6000000000 AND p.claimed_at + 6000000000
                  AND (d.target = p.target OR (ends_with(d.target, '/') AND (d.board_id = p.board_id OR d.code = 'Retained context')))
                WHERE NOT starts_with(d.code, 'pickup:')
                QUALIFY count(*) OVER (PARTITION BY d.id) = 1),
            measured AS (
                SELECT session_id, target, generation, claimed_at, code, sum(reply_bytes) / 4.0 AS estimated
                FROM attributed WHERE claimed_at >= $prev GROUP BY ALL),
            categories AS (SELECT unnest(['Standing instructions', 'Task brief', 'Retained context']) AS code)
            SELECT c.code AS key, avg(m.estimated) FILTER (WHERE claimed_at >= $from) AS cur,
                   avg(m.estimated) FILTER (WHERE claimed_at < $from) AS prev,
                   count(m.generation) FILTER (WHERE claimed_at >= $from) AS cur_n,
                   count(m.generation) FILTER (WHERE claimed_at < $from) AS prev_n
            FROM categories c LEFT JOIN measured m USING (code) GROUP BY c.code
            UNION ALL
            SELECT 'Observed pickups', NULL, NULL, count(*) FILTER (WHERE claimed_at >= $from),
                   count(*) FILTER (WHERE claimed_at >= $prev AND claimed_at < $from) FROM pickups
            """,
        [NoisiestTools] = $"""
            SELECT tool || ' [' || CASE WHEN background_call THEN 'background' WHEN NOT background_call THEN 'model-facing' ELSE 'unknown' END || ']' AS key,
                   sum(reply_bytes) FILTER (WHERE at_ticks >= $from) AS cur, sum(reply_bytes) FILTER (WHERE at_ticks < $from) AS prev,
                   coalesce(sum(calls) FILTER (WHERE at_ticks >= $from), 0)::BIGINT AS cur_n, coalesce(sum(calls) FILTER (WHERE at_ticks < $from), 0)::BIGINT AS prev_n
            FROM tool_traffic WHERE {Window} GROUP BY tool, background_call ORDER BY coalesce(cur, 0) DESC, key
            """,
        // Minutes from a task's workflow becoming ready to its first claim, for claims in the period: a proxy for how long ready work
        // waits for an owner, since the hub records no assignment.
        [ManagerAssignmentLatency] = $"""
            WITH {HistoryCoverage}, events AS (
                SELECT board_id, task_id, id, at_ticks, workflow_state, CASE WHEN tool = 'task_claim' THEN 'claim' ELSE workflow_state END AS ev
                FROM tool_calls
                WHERE repository_id = $repository AND ok AND task_id IS NOT NULL AND at_ticks < $now
                  AND (tool = 'task_claim' OR (tool = 'task_update' AND workflow_state IS NOT NULL))),
            ordered AS (SELECT *, lag(ev) OVER w AS before, lag(workflow_state IGNORE NULLS) OVER w AS before_state
                FROM events WINDOW w AS (PARTITION BY board_id, task_id ORDER BY at_ticks, id)),
            changes AS (
                SELECT ev, at_ticks, before_state, lead(ev) OVER w AS next_ev, lead(at_ticks) OVER w AS next_at
                FROM ordered WHERE before IS DISTINCT FROM ev WINDOW w AS (PARTITION BY board_id, task_id ORDER BY at_ticks, id)),
            waits AS (
                SELECT next_at >= $from AS in_cur, (next_at - at_ticks) / 600000000.0 AS v FROM changes
                WHERE ev = 'ready' AND next_ev = 'claim' AND next_at >= $prev
                    AND (before_state IS NOT NULL OR NOT (SELECT incomplete FROM coverage)))
            {Average("waits")}
            """,
        // Counts: closures, reopened tasks (completed, then ready or blocked again), failed actions and actions a recovery abandoned
        // (external effects unknown), each attempt counted once at its first such report (a recovery or an acceptance repeats the outcome),
        // and retried actions (each attempt after the first).
        [QualityGuardrails] = $"""
            WITH {WorkflowStates},
            events AS (
                SELECT CASE WHEN workflow_state = 'completed' THEN 'closures' ELSE 'reopened' END AS key, at_ticks FROM states
                WHERE at_ticks >= $prev AND before IS DISTINCT FROM workflow_state AND (workflow_state = 'completed' OR before = 'completed')
                UNION ALL
                SELECT key, first_at FROM (
                    SELECT CASE outcome WHEN 'failed' THEN 'failed_actions' ELSE 'abandoned_actions' END AS key, min(at_ticks) AS first_at
                    FROM action_reports WHERE repository_id = $repository AND outcome IN ('failed', 'abandoned')
                    GROUP BY board_id, task_id, action_id, attempt, outcome)
                WHERE first_at >= $prev AND first_at < $now
                UNION ALL
                SELECT 'retried_actions', first_at FROM (
                    SELECT min(at_ticks) AS first_at FROM action_reports WHERE repository_id = $repository AND attempt > 1
                    GROUP BY board_id, task_id, action_id, attempt)
                WHERE first_at >= $prev AND first_at < $now),
            keys AS (SELECT unnest(['abandoned_actions', 'closures', 'reopened', 'failed_actions', 'retried_actions']) AS key)
            SELECT k.key, count(e.at_ticks) FILTER (WHERE e.at_ticks >= $from) AS cur, count(e.at_ticks) FILTER (WHERE e.at_ticks < $from) AS prev,
                   count(e.at_ticks) FILTER (WHERE e.at_ticks >= $from) AS cur_n, count(e.at_ticks) FILTER (WHERE e.at_ticks < $from) AS prev_n
            FROM keys k LEFT JOIN events e USING (key) GROUP BY k.key ORDER BY k.key
            """,
        // Offer outcomes per item kind, as '<kind>:<outcome>'. cur_n and prev_n are all outcomes of that kind, so cur / cur_n is a share.
        [AttentionOutcomesByKind] = $"""
            SELECT item_kind || ':' || outcome AS key,
                   count(*) FILTER (WHERE at_ticks >= $from) AS cur, count(*) FILTER (WHERE at_ticks < $from) AS prev,
                   sum(count(*) FILTER (WHERE at_ticks >= $from)) OVER (PARTITION BY item_kind) AS cur_n,
                   sum(count(*) FILTER (WHERE at_ticks < $from)) OVER (PARTITION BY item_kind) AS prev_n
            FROM attention_outcomes WHERE {Window} GROUP BY item_kind, outcome ORDER BY key
            """,
        // Manager alerts (Relay:Feedback:Alerts), run by the anomaly monitor only.
        // A role's relay tokens (the hub's own counts of requests and replies) per task its sessions touched.
        [AnalyticsQueryNames.TokensPerTaskByRole] = $"""
            WITH per_role AS (
                SELECT at_ticks >= $from AS in_cur, coalesce(role, '') AS role, CAST(sum(relay_tokens) AS DOUBLE) AS tokens,
                       count(DISTINCT board_id || '/' || task_id) AS tasks
                FROM tool_measurements WHERE {Window} AND (request_tokens IS NOT NULL OR reply_tokens IS NOT NULL) GROUP BY ALL)
            SELECT role AS key, max(tokens / nullif(tasks, 0)) FILTER (WHERE in_cur) AS cur, max(tokens / nullif(tasks, 0)) FILTER (WHERE NOT in_cur) AS prev,
                   coalesce(max(tasks) FILTER (WHERE in_cur), 0) AS cur_n, coalesce(max(tasks) FILTER (WHERE NOT in_cur), 0) AS prev_n
            FROM per_role GROUP BY role ORDER BY coalesce(cur, 0) DESC, key
            """,
        // The share of a tool's replies that were compacted to their token budget.
        [AnalyticsQueryNames.CompactionRateByTool] = $"""
            SELECT tool AS key,
                   coalesce(sum(calls) FILTER (WHERE kind = 'budget' AND code LIKE 'step%' AND at_ticks >= $from), 0) / nullif(sum(calls) FILTER (WHERE kind = 'call' AND at_ticks >= $from), 0) AS cur,
                   coalesce(sum(calls) FILTER (WHERE kind = 'budget' AND code LIKE 'step%' AND at_ticks < $from), 0) / nullif(sum(calls) FILTER (WHERE kind = 'call' AND at_ticks < $from), 0) AS prev,
                   coalesce(sum(calls) FILTER (WHERE kind = 'call' AND at_ticks >= $from), 0)::BIGINT AS cur_n, coalesce(sum(calls) FILTER (WHERE kind = 'call' AND at_ticks < $from), 0)::BIGINT AS prev_n
            FROM activity_measurements WHERE {Window} AND kind IN ('call', 'budget') AND tool IS NOT NULL GROUP BY tool ORDER BY coalesce(cur, 0) DESC, key
            """,
        // Each session's busiest hour of relay tokens in the current period, against the median session-hour of its role over both periods.
        [AnalyticsQueryNames.SessionTokenOutliers] = $"""
            WITH hours AS (
                SELECT at_ticks >= $from AS in_cur, coalesce(role, '') AS role, session_id, at_ticks // 36000000000 AS hour, CAST(sum(relay_tokens) AS DOUBLE) AS v
                FROM tool_measurements WHERE {Window} AND session_id IS NOT NULL AND (request_tokens IS NOT NULL OR reply_tokens IS NOT NULL) GROUP BY ALL),
            medians AS (SELECT role, median(v) AS m, count(*) AS n FROM hours GROUP BY role),
            peaks AS (SELECT role, session_id, max(v) AS v FROM hours WHERE in_cur GROUP BY ALL)
            SELECT p.session_id AS key, p.v AS cur, m.m AS prev, m.n AS cur_n, m.n AS prev_n
            FROM peaks p JOIN medians m USING (role) ORDER BY p.v / nullif(m.m, 0) DESC NULLS LAST, key
            """
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every name, in the order the documentation lists them.</summary>
    public static IReadOnlyList<string> Names => AnalyticsQueryNames.All;

    /// <summary>Parameters a named query accepts besides the repository, which the hub always supplies.</summary>
    public static readonly IReadOnlyList<string> Parameters = ["days"];

    public static bool TryGet(string name, out string sql) => Queries.TryGetValue(name, out sql!);
}
