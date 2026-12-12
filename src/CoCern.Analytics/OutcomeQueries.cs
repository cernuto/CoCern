namespace CoCern.Analytics;

/// <summary>Observational comparisons over the hourly snapshot. A work item enters a cohort only once, on its first retained complete pickup.</summary>
internal static class OutcomeQueries
{
    private const string Pickups = """
        pickups AS (
            SELECT board_id, task_id, at_ticks AS picked, session_id
            FROM activity
            WHERE repository_id = $repository AND kind = 'pickup_context' AND starts_with(code, 'pickup:')
              AND at_ticks < $now AND task_id <> ''
            QUALIFY row_number() OVER (PARTITION BY board_id, task_id ORDER BY at_ticks, id) = 1)
        """;

    // members has one row per task to include. Aggregate each source separately so action attempts
    // cannot multiply calls or blocked spells. Include only observations since the index pickup.
    private const string Outcomes = """
        calls AS (
            SELECT m.board_id, m.root, t.task_id, t.at_ticks, t.id, t.session_id, t.ok, t.tool,
                   t.workflow_state, t.request_tokens, t.reply_tokens
            FROM members m JOIN tool_calls t USING (board_id, task_id)
            WHERE t.repository_id = $repository AND t.at_ticks >= m.picked AND t.at_ticks < $now),
        traffic AS (
            SELECT board_id, root, count(*) AS calls,
                   sum(request_tokens + reply_tokens) AS relay,
                   count(request_tokens + reply_tokens) * 100.0 / count(*) AS coverage
            FROM calls GROUP BY board_id, root),
        transitions AS (
            SELECT board_id, root, task_id, at_ticks, workflow_state,
                   lag(workflow_state) OVER w AS previous_state, lead(at_ticks) OVER w AS next_at
            FROM calls WHERE tool = 'task_update' AND ok AND workflow_state IS NOT NULL
            WINDOW w AS (PARTITION BY board_id, root, task_id ORDER BY at_ticks, id)),
        progress AS (
            SELECT board_id, root,
                   max(at_ticks) FILTER (WHERE task_id = root AND workflow_state = 'completed'
                       AND previous_state IS DISTINCT FROM 'completed') AS finished,
                   count(*) FILTER (WHERE previous_state = 'completed' AND workflow_state <> 'completed') AS reopened,
                   sum(next_at - at_ticks) FILTER (WHERE workflow_state = 'blocked') / 600000000.0 AS blocked_minutes
            FROM transitions GROUP BY board_id, root),
        corrections AS (
            SELECT m.board_id, m.root, count(*) FILTER (WHERE a.attempt > 1 OR a.outcome IN ('failed', 'abandoned')) AS retries
            FROM members m JOIN action_reports a USING (board_id, task_id)
            WHERE a.repository_id = $repository AND a.at_ticks >= m.picked AND a.at_ticks < $now
            GROUP BY m.board_id, m.root),
        outcomes AS (
            SELECT c.*, t.calls, t.relay, t.coverage, p.reopened, p.blocked_minutes, a.retries,
                   CASE WHEN c.completed THEN (p.finished - c.picked) / 600000000.0 END AS elapsed
            FROM cohorts c LEFT JOIN traffic t USING (board_id, root)
                LEFT JOIN progress p USING (board_id, root) LEFT JOIN corrections a USING (board_id, root))
        """;

    private const string Means = """
        SELECT label AS key, avg(measure) FILTER (WHERE current_group) AS cur,
               avg(measure) FILTER (WHERE NOT current_group) AS prev,
               count(measure) FILTER (WHERE current_group) AS cur_n,
               count(measure) FILTER (WHERE NOT current_group) AS prev_n
        FROM observations GROUP BY label ORDER BY key
        """;

    public const string Delegation = $"""
        WITH {Pickups}, {NamedQueries.UsageReports},
        bindings AS (
            SELECT board_id, 'grant:' || g.key AS grant_ref, g.value ->> '$.rootTaskId' AS goal_root
            FROM board_doc b, json_each(b.doc -> '$.goalBindings') g WHERE b.repository_id = $repository),
        links AS (
            SELECT d.board_id, d.task_id, coalesce(nullif(d.task ->> '$.parentTaskId', ''), nullif(b.goal_root, d.task_id)) AS parent,
                   (d.task ->> '$.workflow.state') = 'completed' AS completed,
                   coalesce(json_array_length(d.task -> '$.reviewFindings'), 0) AS findings
            FROM task_doc d LEFT JOIN bindings b ON b.board_id = d.board_id AND b.grant_ref = (d.task ->> '$.goalAuthorityRef')
            WHERE d.repository_id = $repository),
        roots AS (
            SELECT board_id, task_id AS root, picked, completed FROM links JOIN pickups USING (board_id, task_id)
            WHERE parent IS NULL AND picked >= $prev),
        members AS (
            SELECT r.board_id, r.root, r.picked, r.completed, d.task_id, d.findings
            FROM roots r JOIN links d ON d.board_id = r.board_id AND coalesce(d.parent, d.task_id) = r.root),
        cohorts AS (
            SELECT board_id, root, picked, completed, picked >= $from AS current_group,
                   CASE WHEN count(*) > 1 THEN 'Delegated' ELSE 'No children' END AS cohort,
                   sum(findings) AS findings
            FROM members GROUP BY board_id, root, picked, completed),
        participants AS (
            SELECT m.board_id, m.root, count(DISTINCT a.session_id) AS workers
            FROM members m JOIN activity a USING (board_id, task_id)
            WHERE a.repository_id = $repository AND a.kind = 'pickup_context' AND starts_with(a.code, 'pickup:')
              AND a.at_ticks >= m.picked AND a.at_ticks < $now AND a.session_id IS NOT NULL
            GROUP BY m.board_id, m.root),
        model_usage AS (
            SELECT m.board_id, m.root, sum(r.tokens) AS reported_tokens,
                   count(DISTINCT r.task_id) * 100.0 / count(DISTINCT m.task_id) AS reported_share
            FROM members m LEFT JOIN reports r ON r.board_id = m.board_id AND r.task_id = m.task_id AND r.at_ticks >= m.picked
            GROUP BY m.board_id, m.root),
        {Outcomes},
        observations AS (
            SELECT current_group, cohort || ' · ' || metric AS label, measure
            FROM outcomes LEFT JOIN participants USING (board_id, root) JOIN model_usage USING (board_id, root),
                 LATERAL (VALUES ('Completed %', completed::INTEGER * 100.0), ('Claiming chats', workers),
                     ('Minutes to close', elapsed), ('Task calls', calls), ('Measured relay tokens', relay),
                     ('Reported model tokens', reported_tokens), ('Tasks reporting usage %', reported_share),
                     ('Calls measured %', coverage), ('Reopenings', reopened), ('Review findings', findings),
                     ('Ended blocked minutes', blocked_minutes), ('Failed or retried actions', retries)) v(metric, measure))
        {Means}
        """;

    // Compare one identifiable change, without pooling unrelated instructions across boards.
    // Require an observed delivery to this session on this board before including an after sample.
    public const string Instructions = $"""
        WITH {Pickups},
        latest AS (
            SELECT b.board_id, l.key AS line_id, cocern_ticks(l.value ->> '$.approvedAt') AS approved
            FROM board_doc b, json_each(b.doc -> '$.standing.lines') l
            WHERE b.repository_id = $repository AND cocern_ticks(l.value ->> '$.approvedAt') < $now
            ORDER BY approved DESC, b.board_id, line_id LIMIT 1),
        exposed AS (
            SELECT p.board_id, p.task_id, p.picked, l.approved, p.picked >= l.approved AS current_group,
                   a.reply_bytes / 4.0 AS instruction_tokens, a.at_ticks AS delivered
            FROM pickups p JOIN latest l USING (board_id)
            ASOF LEFT JOIN (SELECT board_id, session_id, at_ticks, reply_bytes FROM activity
                WHERE repository_id = $repository AND kind = 'pickup_context' AND code = 'Standing instructions') a
              ON p.board_id = a.board_id AND p.session_id = a.session_id AND p.picked >= a.at_ticks
            WHERE p.picked >= l.approved - ($from - $prev) AND (p.picked < l.approved OR p.picked >= $from)),
        cohorts AS (
            SELECT e.board_id, e.task_id AS root, e.picked, e.current_group, e.instruction_tokens,
                   (d.task ->> '$.workflow.state') = 'completed' AS completed
            FROM exposed e JOIN task_doc d USING (board_id, task_id)
            WHERE d.repository_id = $repository AND (NOT e.current_group OR e.delivered >= e.approved)),
        members AS (SELECT board_id, root, root AS task_id, picked FROM cohorts),
        {Outcomes},
        observations AS (
            SELECT current_group, label, measure FROM outcomes,
                 LATERAL (VALUES ('Completed %', completed::INTEGER * 100.0), ('Minutes to close', elapsed),
                     ('Task calls', calls), ('Standing tokens delivered', instruction_tokens),
                     ('Reopenings', reopened), ('Failed or retried actions', retries)) v(label, measure))
        SELECT 'Approved ' || strftime(cocern_at(l.approved), '%Y-%m-%d %H:%M UTC') || ' · ' ||
               left(l.board_id, 80) || ' / ' || left(l.line_id, 80) AS key,
               NULL::DOUBLE AS cur, NULL::DOUBLE AS prev,
               (SELECT count(*) FROM cohorts WHERE current_group) AS cur_n,
               (SELECT count(*) FROM cohorts WHERE NOT current_group) AS prev_n
        FROM latest l
        UNION ALL
        {Means}
        """;
}
