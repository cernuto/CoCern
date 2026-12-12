using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Analytics;
using CoCern.Contracts;
using CoCern.Contracts.Dashboard;
using CoCern.Core;
using CoCern.Domain;
using CoCern.Host.Dashboard;
using CoCern.Storage;
using static CoCern.Contracts.RelayErrorCodes;
using static CoCern.Domain.Replies;

namespace CoCern.Host;

/// <summary>Bounded projections of the same observations, reports and sanitized log entries the dashboard uses.</summary>
internal static class OperatorReports
{
    internal static async Task<RelayReply> RunAsync(IServiceProvider services, RelayCaller caller, string tool, JsonObject args, CancellationToken cancellationToken)
    {
        if (!caller.IsAdministrator) return Error(AdministratorRequired);
        var repository = args["repositoryId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(repository) || !caller.MayAccess(repository)) return Error(RepositoryDenied);
        var counter = services.GetService<ITokenCounter>();
        var search = tool is RelayTools.ActivitySearch or RelayTools.LogSearch;
        var limit = args["limit"]?.GetValue<int>() ?? (search ? 10 : 8);
        if (limit < 1 || limit > (search ? 20 : 16)) return Error(InvalidArguments, new { field = "limit" });
        switch (tool)
        {
            case RelayTools.IncidentList:
            case RelayTools.EfficiencyReport:
                var snapshot = await services.GetRequiredService<DashboardEfficiency>().SnapshotAsync(repository, cancellationToken);
                if (tool == RelayTools.EfficiencyReport) return Report(new
                {
                    snapshot.RepositoryId, snapshot.WindowStart, snapshot.WindowEnd, snapshot.ActivityCoverageStart,
                    snapshot.Truncated, snapshot.Unavailable, snapshot.DroppedActivityEvents,
                    snapshot.Calls, snapshot.BackgroundCalls, snapshot.RequestBytes, snapshot.ReplyBytes,
                    snapshot.EstimatedRequestTokens, snapshot.EstimatedReplyTokens, snapshot.ReplyTokenSamples,
                    snapshot.Watcher, snapshot.NodeWatcher, snapshot.OtherBackground, snapshot.TaskBrief, snapshot.FocusedDocument
                });
                if (snapshot.Incidents is not { } incidents) return Error(Unavailable);
                return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, incidents.Groups.Length), kept => new
                {
                    snapshot.RepositoryId, snapshot.WindowStart, snapshot.WindowEnd, snapshot.DroppedActivityEvents,
                    incidents.Samples, incidents.TotalGroups, groups = incidents.Groups[..kept],
                    truncated = snapshot.Truncated || incidents.Truncated || kept < incidents.TotalGroups
                }, counter, least: 0));

            case RelayTools.ActivitySearch:
            case RelayTools.LogSearch:
                var query = args["query"]?.GetValue<string>();
                if (query is not null && (string.IsNullOrWhiteSpace(query) || query.Length > 100 || query.Any(char.IsControl)))
                    return Error(InvalidArguments, new { field = "query" });
                var minutes = args["minutes"]?.GetValue<int>() ?? 60;
                if (minutes is < 1 or > 1440) return Error(InvalidArguments, new { field = "minutes" });
                var now = DateTimeOffset.UtcNow;
                var from = now.AddMinutes(-minutes);
                if (tool == RelayTools.ActivitySearch)
                {
                    if (services.GetService<SqliteStore>() is not { } store) return Error(Unavailable);
                    ActivitySearchResult? activity;
                    try { activity = await store.SearchActivityAsync(repository, from, now, query, limit, cancellationToken); }
                    catch (System.Data.Common.DbException) { return Error(Unavailable); }
                    if (activity is null) return Error(Unavailable);
                    return Ok(AdminToolsService.Fitted(tool, activity.Rows.Length, kept => new
                    {
                        scope = "repository", repositoryId = repository, from, to = now, source = "raw activity excluding rollups",
                        activity.Scanned, activity.OldestScannedAt, activity.DroppedActivityEvents,
                        rows = activity.Rows[..kept], truncated = activity.Truncated || kept < activity.Rows.Length
                    }, counter, least: 0));
                }
                // This is the dashboard's fixed-message buffer. Never search process logs or exception text.
                var buffer = services.GetRequiredService<DashboardLogBuffer>().Snapshot();
                var matches = buffer.Where(row => row.Timestamp >= from && row.Timestamp <= now
                    && (query is null || $"{row.Level} {row.Category} {row.Message}".Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(row => row.Sequence).ToArray();
                return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, matches.Length), kept => new
                {
                    scope = "hub-wide", source = "dashboard log buffer", from, to = now,
                    oldestBufferedAt = buffer.FirstOrDefault()?.Timestamp, buffered = buffer.Length, rows = matches[..kept], truncated = kept < matches.Length
                }, counter, least: 0));

            case RelayTools.AnalyticsCompare:
                var days = args["days"]?.GetValue<int>() ?? 7;
                if (days is < 1 or > 14) return Error(InvalidArguments, new { field = "days" });
                var report = args["report"]?.GetValue<string>();
                if (report is not null && (report == AnalyticsQueryNames.TestEffort || !AnalyticsQueryNames.All.Contains(report)))
                    return Error(InvalidArguments, new { field = "report" });
                var comparison = await services.GetRequiredService<DashboardAnalytics>().SnapshotAsync(caller.PrincipalId, repository, days, cancellationToken, report);
                return Comparison(comparison, counter, report is not null);

            case RelayTools.NodeStatus:
            case RelayTools.SupportReport:
                return await MachinesAsync(services, tool, limit, counter, cancellationToken);
            default:
                return Error(UnknownTool);
        }
    }

    private static RelayReply Report(object value) => Ok(JsonSerializer.SerializeToNode(value, ToolResults.JsonOptions)!);

    private static RelayReply Comparison(DashboardAnalyticsSnapshot snapshot, ITokenCounter? counter, bool single)
    {
        // The broad view shows one row per query. The caller can drill into a named report separately.
        var queries = snapshot.Queries;
        return Ok(AdminToolsService.Fitted(RelayTools.AnalyticsCompare, single ? Math.Min(20, queries.FirstOrDefault()?.Rows.Length ?? 0) : queries.Length, kept => new
        {
            snapshot.RepositoryId, snapshot.Status, snapshot.Message, snapshot.Days, snapshot.SnapshotAt,
            truncated = !single && kept < queries.Length,
            reports = queries.Take(single ? 1 : kept).Select(q => new
            {
                q.Name, q.Error, truncated = q.Truncated || q.Rows.Length > (single ? kept : 1),
                rows = q.Rows.Take(single ? kept : 1)
            })
        }, counter, least: 0));
    }

    private static async Task<RelayReply> MachinesAsync(IServiceProvider services, string tool, int limit, ITokenCounter? counter, CancellationToken ct)
    {
        // The collector can be asleep when no dashboard is open. Sample inventory for this call.
        var now = DateTimeOffset.UtcNow;
        var (observation, unavailable) = await AdminToolsService.ObserveAsync(services, now, ct);
        if (observation is null) return Error(Unavailable, new { message = unavailable });
        var connect = services.GetRequiredService<DashboardConnect>();
        var offered = services.GetService<AdapterZipCache>() is { } cache ? await connect.OfferedReleaseAsync(cache, ct) : null;
        var machines = observation.Machines.Select(m => m with { AdapterCurrent = DashboardConnect.AdapterCurrent(m.AdapterDllSha256, offered) })
            .OrderByDescending(m => m.AdapterCurrent == false).ThenBy(m => m.Reachable).ThenBy(m => m.LastSeenAt).ToArray();
        if (tool == RelayTools.NodeStatus)
            return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, machines.Length), kept => new
            {
                scope = "hub-wide", observedAt = now, total = machines.Length, observation.SessionsTruncated,
                offeredAdapterVersion = offered?.Package.ProductVersion,
                outdated = machines.Count(m => m.AdapterCurrent == false), unknown = machines.Count(m => m.AdapterCurrent is null),
                machines = machines.Take(kept).Select(m => new { m.MachineId, m.Name, m.Reachable, m.LastSeenAt, m.SessionCount, m.AdapterVersion, m.AdapterCurrent }),
                truncated = kept < machines.Length
            }, counter, least: 0));

        var traces = services.GetRequiredService<DashboardConnectionDiagnostics>().Read();
        var connections = await SupportReport.ReadConnectionsAsync(connect, ct);
        var analytics = services.GetService<IAnalyticsQueries>() as AnalyticsService;
        DatabaseMetrics? database;
        try { database = await services.GetRequiredService<IRelayObservationSource>().ReadDatabaseMetricsAsync(cancellationToken: ct); }
        catch (System.Data.Common.DbException) { database = null; }
        var sample = services.GetRequiredService<DashboardCollector>().Current with
        {
            Machines = machines, Sessions = observation.Sessions, SessionsTruncated = observation.SessionsTruncated,
            ObservedAt = now, Database = database ?? new() { Warning = "Database metrics unavailable." }
        };
        var generated = DateTimeOffset.UtcNow;
        return Ok(AdminToolsService.Fitted(tool, Math.Min(16, machines.Length), kept => new
        {
            scope = "hub-wide", total = machines.Length, truncated = kept < machines.Length,
            report = SupportReport.Describe(sample, traces, connections, analytics?.SnapshotAt, generated, kept)
        }, counter, least: 0));
    }
}
