using System.Text.Json;
using CoCern.Analytics;
using CoCern.Contracts.Dashboard;
using CoCern.Core;

namespace CoCern.Host.Dashboard;

/// <summary>Export only allowlisted metrics. Never serialize the underlying dashboard, trace or setup records.</summary>
internal static class SupportReport
{
    internal static async Task<IResult> DownloadAsync(HttpContext context, DashboardCollector collector,
        DashboardConnectionDiagnostics diagnostics, DashboardConnect connect)
    {
        if (!DashboardConnect.OnThisPc(context)) return Results.StatusCode(403);
        context.Response.Headers.CacheControl = "no-store";
        var observed = collector.Current;
        var analytics = context.RequestServices.GetService<IAnalyticsQueries>() as AnalyticsService;
        var traces = diagnostics.Read();
        var connections = await ReadConnectionsAsync(connect, context.RequestAborted);
        var report = Describe(observed, traces, connections, analytics?.SnapshotAt, DateTimeOffset.UtcNow);
        return Results.File(JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
            "application/json", "cocern-support.json");
    }

    internal static async Task<DashboardConnectStatus?> ReadConnectionsAsync(DashboardConnect connect, CancellationToken cancellationToken)
    {
        DashboardConnectStatus? connections = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try { connections = await connect.StatusAsync(null, budget.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return connections;
    }

    private static string? NumericVersion(string? input) =>
        Version.TryParse(input?.Split('+', '-')[0], out var version) ? version.ToString() : null;

    internal static object Describe(DashboardSnapshot sample, ConnectionDiagnosticsSnapshot traces,
        DashboardConnectStatus? connections, DateTimeOffset? snapshotAt, DateTimeOffset now, int? machineLimit = null)
    {
        var tips = new List<string>();
        var unreachable = sample.Machines.Count(x => !x.Reachable);
        var outdated = sample.Machines.Count(x => x.AdapterCurrent == false);
        var unmatched = sample.Sessions.Count(s => s.IncarnationMismatch);
        var staleRoutes = sample.Sessions.Count(s => s.RouteFreshUntil <= now);
        var missingProof = sample.Sessions.Count(s => !s.FirstMcpCallAt.HasValue);
        var codex = connections?.Clients.FirstOrDefault(c => c.Id == ConnectClients.Codex);
        var native = codex?.Readiness;
        var failures = traces.Events.Where(e => e.Outcome is not ("ok" or "passed" or "success")).ToArray();
        if (unreachable > 0) tips.Add("Check node reachability and the last heartbeat on Sessions.");
        if (outdated > 0) tips.Add("Review adapter build mismatches on the affected PCs.");
        if (missingProof > 0 || unmatched > 0 || failures.Length > 0)
            tips.Add("Use Connect to verify a foreground MCP call from the affected chat and inspect the failing stage.");
        if (staleRoutes > 0) tips.Add("Recheck wake reachability before assigning time-sensitive work.");
        if (sample.Database.Warning is not null || sample.Database.ObservedAt is null) tips.Add("Review database status on the hub.");
        if (!snapshotAt.HasValue || now - snapshotAt > TimeSpan.FromHours(2)) tips.Add("Check the analytics snapshot age and configured schedule.");
        if (native is { HooksInstalled: true, StartupObserved: false }) tips.Add("Check native startup evidence in the active Codex profile.");
        return new
        {
            format = 1, generatedAt = now, observedAt = sample.ObservedAt, hubVersion = NumericVersion(sample.Host.Version),
            runtime = Environment.Version.ToString(), sample.Host.StartedAt, sample.SessionsTruncated,
            machines = sample.Machines.Take(machineLimit ?? sample.Machines.Length).Select((m, i) => new { number = i + 1, m.Reachable, m.SessionCount,
                adapterVersion = NumericVersion(m.AdapterVersion), m.AdapterCurrent, m.LastSeenAt }),
            sessions = new { observed = sample.Sessions.Length, missingProof, unmatched, staleRoutes,
                unknownRoutes = sample.Sessions.Count(x => !x.RouteFreshUntil.HasValue), reachable = sample.Sessions.Count(x => x.Reachable),
                withUnreadMail = sample.Sessions.Count(x => x.UnreadMessages > 0) },
            connection = new { checkAvailable = connections is { Unavailable: null }, checkedClients = connections?.Clients.Length,
                configurationErrors = connections?.Clients.Count(c => c.State == ConnectStates.Error),
                hooksInstalled = native?.HooksInstalled, skillInstalled = native?.SkillInstalled, startupObserved = native?.StartupObserved,
                sessionVerified = native?.SessionVerified, wakeReady = native?.WakeReady, native?.CapturedAt },
            recentTraces = new { sampledEvents = traces.Events.Length, failedStages = failures.Length,
                failuresByStage = failures.GroupBy(e => e.Stage switch
                {
                    "queue" or "drain" or "backend_start" or "native_registration" or "hub_to_headers" or "http_headers"
                        or "http_body" or "hub_execution" or "transport_total" or "total" or "mcp_initialize" or "mcp_list_tools"
                        or "mcp_call_tool" or "mcp_list_resources" or "mcp_list_resource_templates" or "mcp_read_resource"
                        or "mcp_list_prompts" or "mcp_get_prompt" or "mcp_ping" => e.Stage,
                    _ => "other"
                }).Select(g => new { stage = g.Key, count = g.Count(), last = g.Max(x => x.StartedAt) }) },
            database = new { sample.Database.ObservedAt, sample.Database.SizeBytes, warning = sample.Database.Warning is not null },
            analytics = new { snapshotAt }, recommendations = tips
        };
    }
}
