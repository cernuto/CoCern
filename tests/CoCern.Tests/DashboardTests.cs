using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using CoCern.Core;
using CoCern.Contracts;
using CoCern.Contracts.Dashboard;
using CoCern.Domain;
using CoCern.Storage;
using CoCern.Host.Dashboard;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace CoCern.Tests;

public sealed class DashboardTests
{

    [Fact]
    public void Tool_failures_keep_only_catalog_metadata_and_hide_arbitrary_values()
    {
        var logs = new DashboardLogBuffer();
        logs.ToolFailure("task_get", CoCern.Contracts.RelayErrorCodes.InvalidArguments, "includeDetails");
        logs.ToolFailure("task_get", CoCern.Contracts.RelayErrorCodes.InvalidArguments, "PRIVATE-FIELD");
        logs.ToolFailure("PRIVATE-TOOL", CoCern.Contracts.RelayErrorCodes.InvalidArguments);
        logs.ToolFailure("task_get", "PRIVATE-CODE");
        logs.ToolFailure("task_get", "Ok");

        var entries = logs.Snapshot();
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry => entry.Message == "task_get failed (InvalidArguments). Field: includeDetails.");
        Assert.Contains(entries, entry => entry.Message == "task_get failed (InvalidArguments).");
        Assert.All(entries, entry => { Assert.Equal("Warning", entry.Level); Assert.Equal("Tool", entry.Category); Assert.Null(entry.SessionId); });
        Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task Traffic_reports_actual_correlated_calls_and_pushes_without_payload_or_observer_feedback()
    {
        await using var host = OperatorHost();
        using var browser = BrowserClient(host);
        (await browser.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token })).EnsureSuccessStatusCode();
        await using var viewer = await StartViewerAsync(host, browser);
        using var agent = host.AuthorizedClient();
        var openedReply = await host.Call(agent, "session_open", new { repositoryId = "repo", requestId = "traffic-open", principalId = "PRIVATE-SPOOFED-PRINCIPAL" });
        using var opened = JsonDocument.Parse(openedReply.GetProperty("dataJson").GetString()!);
        var sessionId = opened.RootElement.GetProperty("sessionId").GetString()!;
        var denied = await agent.PostAsJsonAsync("/api/tools/get_status", new { repositoryId = "forbidden", sessionId = "PRIVATE-FAKE-SESSION", sessionToken = "PRIVATE-TOKEN", text = "PRIVATE-MESSAGE" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var invalid = await agent.PostAsJsonAsync("/api/tools/task_get", new { repositoryId = "repo", taskId = "PRIVATE-TASK", includeDetails = true, sessionToken = "PRIVATE-TOKEN", text = "PRIVATE-MESSAGE" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        await host.Services.GetRequiredService<ICoordinationNotifier>().NotifyAsync(sessionId, "PRIVATE-EVENT-ID");
        CoCern.Contracts.Dashboard.DashboardSnapshot? snapshot = null;
        for (var attempt = 0; attempt < 70; attempt++)
        {
            snapshot = await browser.GetFromJsonAsync<CoCern.Contracts.Dashboard.DashboardSnapshot>("/dashboard/api/snapshot");
            if (snapshot!.Traffic.Any(item => item.Kind == "push")) break;
            await Task.Delay(50);
        }
        var calls = snapshot!.Traffic.Where(item => item.Name == "session_open").ToArray();
        Assert.Equal(new[] { "request", "response" }, calls.Select(item => item.Kind));
        Assert.NotNull(calls[0].CorrelationId);
        Assert.Equal(calls[0].CorrelationId, calls[1].CorrelationId);
        Assert.NotNull(calls[1].DurationMilliseconds);
        Assert.All(calls, item => { Assert.Null(item.SessionId); Assert.Equal("test-user", item.PrincipalId); });
        Assert.Contains(snapshot.Traffic, item => item.Kind == "push" && item.Name == "coordination.changed" && item.SessionId == sessionId);
        Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(snapshot.Traffic));
        Assert.Contains(snapshot.Logs, item => item.Category == "Tool" && item.Message == "get_status failed (RepositoryDenied).");
        Assert.Contains(snapshot.Logs, item => item.Category == "Tool" && item.Message == "task_get failed (InvalidArguments). Field: includeDetails.");
        Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(snapshot.Logs));
        Assert.DoesNotContain(snapshot.Traffic, item => item.Name.Contains("dashboard", StringComparison.OrdinalIgnoreCase));
        Assert.True(snapshot.Traffic.Length <= 120);
    }

    [Fact]
    public async Task Dashboard_serves_its_wasm_shell_and_deep_links_without_capturing_other_routes()
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host);
        var shell = await client.GetAsync("/dashboard/");
        Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
        Assert.True(shell.Headers.CacheControl?.NoCache);
        Assert.Contains("<base href=\"/dashboard/\"", await shell.Content.ReadAsStringAsync());
        using var deepLink = await client.GetAsync("/dashboard/sessions");
        Assert.Equal(HttpStatusCode.OK, deepLink.StatusCode);
        Assert.True(deepLink.Headers.CacheControl?.NoCache);
        using var missingAsset = await client.GetAsync("/dashboard/_framework/missing-startup-file.wasm");
        Assert.Equal(HttpStatusCode.NotFound, missingAsset.StatusCode);
        Assert.True(missingAsset.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/unrelated/deep-link")).StatusCode);
    }

    [Theory]
    [InlineData("Relay:Dashboard:ViewerPrincipalIds:0", "revoked")]
    [InlineData("Relay:Clients:0:IsAdministrator", "false")]
    [InlineData("Relay:Clients:0:PrincipalId", "removed")]
    [InlineData("Relay:Clients:0:Token", "PRIVATE-ROTATED-TEST-CREDENTIAL")]
    public async Task Revoking_operator_policy_closes_the_existing_observer_stream_and_rejects_cookie(string key, string value)
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host);
        var login = await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token });
        login.EnsureSuccessStatusCode();
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
        await using var connection = new HubConnectionBuilder().WithUrl("https://localhost/dashboard/hub", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
            options.Headers["Cookie"] = cookie;
            options.Headers["Origin"] = "https://localhost";
        }).Build();
        var frame = new TaskCompletionSource<CoCern.Contracts.Dashboard.DashboardSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<CoCern.Contracts.Dashboard.DashboardSendPulse[]>("directSends", _ => { sends.TrySetResult(); });
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<CoCern.Contracts.Dashboard.DashboardSnapshot>("snapshot", snapshot => frame.TrySetResult(snapshot));
        connection.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await connection.StartAsync();
        var observed = await frame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(observed.InstanceId);
        Assert.True((await connection.InvokeAsync<CoCern.Contracts.Dashboard.DashboardSnapshot>("GetSnapshot")).Revision >= observed.Revision);
        host.Services.GetRequiredService<IConfiguration>()[key] = value;
        host.Services.GetRequiredService<CoCern.Host.Dashboard.DashboardConnections>().PublishSend(
            new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/dashboard/api/auth")).StatusCode);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sends.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dashboard_replays_the_recorded_answer_after_its_owner_closes(bool useOperatorTool)
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host);
        using var login = await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token });
        login.EnsureSuccessStatusCode();
        using var worker = host.AuthorizedClient();
        var opened = await host.Call(worker, "session_open", new { repositoryId = "repo", requestId = "open-owner" });
        using var session = JsonDocument.Parse(opened.GetProperty("dataJson").GetString()!);
        var sessionId = session.RootElement.GetProperty("sessionId").GetString()!;
        var sessionToken = session.RootElement.GetProperty("sessionToken").GetString()!;
        const string taskId = "dashboard-choice";
        var create = await host.Call(worker, "task_update", new { repositoryId = "repo", requestId = "create", sessionId, sessionToken, taskId, expectedVersion = 0 });
        var claim = await host.Call(worker, "task_claim", new { repositoryId = "repo", requestId = "claim", sessionId, sessionToken, taskId, expectedVersion = create.GetProperty("version").GetInt64() });
        var workflow = JsonNode.Parse("""
            {"state":"blocked","packet":{"goal":"choose layout","target":"dashboard","authorityRef":"test","restoration":"none","stopCondition":"answered"},
             "criteria":[{"id":"choice","description":"layout selected","result":"not_run"}],
             "blockers":[{"kind":"human_decision","id":"layout","summary":"Which layout?","recheckCondition":"Resume work","options":["Wide","Narrow"],"recommendedOption":"Wide"}]}
            """);
        var blocked = await host.Call(worker, "task_update", new { repositoryId = "repo", requestId = "block", sessionId, sessionToken, taskId, expectedVersion = claim.GetProperty("version").GetInt64(), workflow });
        var answer = new DashboardHumanAnswer("repo", "default", taskId, blocked.GetProperty("version").GetInt64(), "layout", "Narrow", Guid.NewGuid().ToString("N"), sessionId);
        if (useOperatorTool)
        {
            // A preview of a forced close must leave the owner available for the decision below.
            var impact = await host.Call(worker, RelayTools.ControlRequest, new { repositoryId = "repo", requestId = "preview-close",
                command = "preview_close_sessions", targetSessionId = sessionId, force = true });
            using var affected = JsonDocument.Parse(impact.GetProperty("dataJson").GetString()!);
            Assert.Equal(1, affected.RootElement.GetProperty("wouldClose").GetInt32());
            Assert.Equal(sessionId, affected.RootElement.GetProperty("ids")[0].GetString());
            var choice = new { repositoryId = "repo", taskId, expectedVersion = answer.TaskVersion, ownerSessionId = sessionId, blockerId = "layout", option = "Narrow", requestId = "preview" };
            var preview = await host.Call(worker, RelayTools.DecisionAnswer, choice);
            using var proposal = JsonDocument.Parse(preview.GetProperty("dataJson").GetString()!);
            var apply = new
            {
                choice.repositoryId, taskId, choice.expectedVersion, choice.ownerSessionId, choice.blockerId, choice.option,
                requestId = answer.RequestId, apply = true, previewId = proposal.RootElement.GetProperty("previewId").GetString(), humanWords = "Use the narrow layout."
            };
            using var changed = await worker.PostAsJsonAsync("/api/tools/" + RelayTools.DecisionAnswer, apply with { option = "Wide", requestId = "changed" });
            Assert.False(changed.IsSuccessStatusCode);
            var recorded = await host.Call(worker, RelayTools.DecisionAnswer, apply);
            Assert.Equal(answer.TaskVersion + 1, recorded.GetProperty("version").GetInt64());
            using var closed = await client.PostAsJsonAsync("/dashboard/api/sessions/close", new { repositoryId = "repo", targetSessionId = sessionId, force = true });
            Assert.Equal(1, (await closed.Content.ReadFromJsonAsync<DashboardCloseSessionsResult>())!.Closed);
            var retried = await host.Call(worker, RelayTools.DecisionAnswer, apply);
            Assert.Equal(recorded.GetProperty("version").GetInt64(), retried.GetProperty("version").GetInt64());
            return;
        }
        const string route = "/dashboard/api/waiting/answer";
        using var first = await client.PostAsJsonAsync(route, answer);
        first.EnsureSuccessStatusCode();
        var receipt = await first.Content.ReadFromJsonAsync<DashboardHumanAnswerResult>();
        Assert.Equal(answer.TaskVersion + 1, receipt!.TaskVersion);
        // An answer recorded before delivery tracking has this exact payload order in its stored fingerprint.
        var originalArgs = new JsonObject
        {
            ["repositoryId"] = "repo", ["boardId"] = "default", ["taskId"] = taskId, ["expectedVersion"] = answer.TaskVersion,
            ["blockerId"] = "layout", ["option"] = "Narrow", ["requestId"] = answer.RequestId, ["expectedOwner"] = sessionId
        };
        var board = host.Services.GetRequiredService<IGrainFactory>().GetGrain<ITaskBoardGrain>(AggregateKinds.BoardKey("repo", "default"));
        var original = await board.ExecuteAsync(new RelayCaller("test-user", true, ["repo"], IsInternal: true), Operations.AnswerHumanBlocker, originalArgs.ToJsonString());
        Assert.True(original.Ok, original.Code);
        Assert.Equal(receipt.TaskVersion, original.Version);
        using var close = await client.PostAsJsonAsync("/dashboard/api/sessions/close", new { repositoryId = "repo", targetSessionId = sessionId, force = true });
        close.EnsureSuccessStatusCode();
        Assert.Equal(1, (await close.Content.ReadFromJsonAsync<DashboardCloseSessionsResult>())!.Closed);

        using var replay = await client.PostAsJsonAsync(route, answer);
        replay.EnsureSuccessStatusCode();
        Assert.Equal(receipt, await replay.Content.ReadFromJsonAsync<DashboardHumanAnswerResult>());
        using var conflict = await client.PostAsJsonAsync(route, answer with { Option = "Wide" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(RelayErrorCodes.RequestConflict, (await conflict.Content.ReadFromJsonAsync<DashboardHumanAnswerResult>())!.Code);
        using var fresh = await client.PostAsJsonAsync(route, answer with { RequestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Conflict, fresh.StatusCode);
        Assert.Equal(RelayErrorCodes.SessionUnknown, (await fresh.Content.ReadFromJsonAsync<DashboardHumanAnswerResult>())!.Code);
    }

    [Fact]
    public async Task Board_stream_targets_its_board_and_revokes_access_before_the_next_broadcast()
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host);
        using var login = await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token });
        login.EnsureSuccessStatusCode();
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
        await using var connection = new HubConnectionBuilder().WithUrl("https://localhost/dashboard/hub/boards", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
            options.Headers["Cookie"] = cookie;
            options.Headers["Origin"] = "https://localhost";
        }).Build();
        var hints = System.Threading.Channels.Channel.CreateUnbounded<long>();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<long>("BoardChanged", revision => { hints.Writer.TryWrite(revision); });
        connection.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await connection.StartAsync();
        await connection.InvokeAsync<string>("WatchBoard", "repo", "default");
        var page = await connection.InvokeAsync<CoCern.Contracts.Dashboard.DashboardBoardPage>("ReadChanges", 0L, null, 0);
        Assert.Empty(page.Items);
        var boards = host.Services.GetRequiredService<CoCern.Host.Dashboard.DashboardBoardNotifier>();
        await boards.BoardChangedAsync("repo", "other", 100, CancellationToken.None);
        using var worker = host.AuthorizedClient();
        var openedReply = await host.Call(worker, "session_open", new { repositoryId = "repo", requestId = "board-observer-session" });
        using var session = JsonDocument.Parse(openedReply.GetProperty("dataJson").GetString()!);
        var opened = session.RootElement;
        async Task CreateTask(string id)
        {
            var reply = await host.Call(worker, "task_update", new
            {
                repositoryId = "repo", requestId = "create-" + id, taskId = id, expectedVersion = 0,
                sessionId = opened.GetProperty("sessionId").GetString(), sessionToken = opened.GetProperty("sessionToken").GetString()
            });
            Assert.True(reply.GetProperty("ok").GetBoolean(), reply.GetProperty("code").GetString());
        }
        await CreateTask("seen");
        var hint = await hints.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var delta = await connection.InvokeAsync<CoCern.Contracts.Dashboard.DashboardBoardPage>("ReadChanges", page.Revision, null, 0);
        Assert.True(delta.Revision > page.Revision);
        Assert.Equal(delta.Revision, hint);
        Assert.Equal("seen", Assert.Single(delta.Items).TaskId);
        host.Services.GetRequiredService<IConfiguration>()["Relay:Dashboard:ViewerPrincipalIds:0"] = "revoked";
        await CreateTask("after-revocation");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(hints.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Dashboard_requires_its_cookie_even_when_relay_bearer_is_valid()
    {
        await using var host = OperatorHost();
        using var client = host.AuthorizedClient();
        client.DefaultRequestHeaders.Add("Origin", "https://localhost");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/dashboard/api/snapshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/dashboard/api/auth")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/dashboard/hub/negotiate?negotiateVersion=1", new { })).StatusCode);
    }

    [Fact]
    public async Task Only_explicitly_allowlisted_admin_can_exchange_a_token_for_viewer_cookie()
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host);
        var response = await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RelayHostFixture.Token, cookie);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dashboard/api/auth")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dashboard/api/snapshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/tools")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/dashboard/api/logout", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/dashboard/api/auth")).StatusCode);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Admin_role_and_explicit_instance_grant_are_both_required(bool administrator, bool grant)
    {
        await using var host = OperatorHost(administrator: administrator, grant: grant);
        using var client = BrowserClient(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token })).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://attacker.example")]
    [InlineData("null")]
    public async Task Login_rejects_missing_or_cross_origin_requests(string? origin)
    {
        await using var host = OperatorHost();
        using var client = BrowserClient(host, origin);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token })).StatusCode);
    }

    [Fact]
    public async Task Remote_plaintext_login_is_rejected_despite_forwarded_headers()
    {
        await using var host = OperatorHost(remoteAddress: IPAddress.Parse("192.0.2.7"));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token })).StatusCode);
    }

    private static RelayHostFixture OperatorHost(bool administrator = true, bool grant = true, IPAddress? remoteAddress = null) => new(remoteAddress: remoteAddress, settings: new Dictionary<string, string?>
    {
        ["Relay:Clients:0:IsAdministrator"] = administrator.ToString(),
        ["Relay:Dashboard:ViewerPrincipalIds:0"] = grant ? "test-user" : "different-user"
    });

    private static HttpClient BrowserClient(RelayHostFixture host, string? origin = "https://localhost")
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        if (origin is not null) client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
    }

    private static async Task<HubConnection> StartViewerAsync(RelayHostFixture host, HttpClient browser)
    {
        var login = await browser.PostAsJsonAsync("/dashboard/api/login", new { token = RelayHostFixture.Token });
        login.EnsureSuccessStatusCode();
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
        var viewer = new HubConnectionBuilder().WithUrl("https://localhost/dashboard/hub", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
            options.Headers["Cookie"] = cookie;
            options.Headers["Origin"] = "https://localhost";
        }).Build();
        try { await viewer.StartAsync(); return viewer; }
        catch { await viewer.DisposeAsync(); throw; }
    }

    private sealed class QuietChatSource : IRelayObservationSource
    {
        public Task<RelayObservation?> ReadObservationAsync(DateTimeOffset now, string incarnationId, CancellationToken cancellationToken = default) => Task.FromResult<RelayObservation?>(new()
        {
            WaitingMail = [new WaitingMail { SessionId = "quiet", RepositoryId = "repo", Sent = [now.AddHours(-1)], LastCallAt = now.AddHours(-2) }]
        });
        public Task<CoCern.Contracts.Dashboard.DatabaseMetrics?> ReadDatabaseMetricsAsync(int rowCountLimit = 10_000, CancellationToken cancellationToken = default) => Task.FromResult<CoCern.Contracts.Dashboard.DatabaseMetrics?>(new());
    }

    private sealed class TruncatedWaitingSource : IRelayObservationSource
    {
        public Task<RelayObservation?> ReadObservationAsync(DateTimeOffset now, string incarnationId, CancellationToken cancellationToken = default)
        {
            var text = new string('\u754c', 256);
            return Task.FromResult<RelayObservation?>(new()
            {
                SessionsTruncated = true,
                Sessions = Enumerable.Range(0, 200).Select(index => new CoCern.Contracts.Dashboard.DashboardSession { SessionId = index.ToString(), Label = text, Provider = text, MachineId = text, MachineName = text, RepositoryId = text }).ToArray()
            });
        }
        public Task<CoCern.Contracts.Dashboard.DatabaseMetrics?> ReadDatabaseMetricsAsync(int rowCountLimit = 10_000, CancellationToken cancellationToken = default) => Task.FromResult<CoCern.Contracts.Dashboard.DatabaseMetrics?>(new());
        public Task<DashboardStandingObservation?> ReadStandingAsync(CancellationToken cancellationToken = default) => Task.FromResult<DashboardStandingObservation?>(new()
        {
            Boards = [new CoCern.Contracts.Dashboard.DashboardStanding { RepositoryId = "repo", BoardId = "default", Proposals = [new CoCern.Contracts.Dashboard.DashboardStandingProposal { Id = "p-1", Kind = "line", Summary = "A line", ProposedAt = DateTimeOffset.UtcNow }] }]
        });
    }

    private sealed class LargeObservationSource : IRelayObservationSource
    {
        public Task<RelayObservation?> ReadObservationAsync(DateTimeOffset now, string incarnationId, CancellationToken cancellationToken = default)
        {
            var text = new string('\u754c', 256);
            return Task.FromResult<RelayObservation?>(new()
            {
                Sessions = Enumerable.Range(0, 200).Select(index => new CoCern.Contracts.Dashboard.DashboardSession { SessionId = index.ToString(), Label = text, Provider = text, MachineId = text, MachineName = text, RepositoryId = text }).ToArray(),
                Machines = Enumerable.Range(0, 256).Select(index => new CoCern.Contracts.Dashboard.DashboardMachine { MachineId = index.ToString(), Name = text }).ToArray()
            });
        }
        public Task<CoCern.Contracts.Dashboard.DatabaseMetrics?> ReadDatabaseMetricsAsync(int rowCountLimit = 10_000, CancellationToken cancellationToken = default) => Task.FromResult<CoCern.Contracts.Dashboard.DatabaseMetrics?>(new());
    }
}
