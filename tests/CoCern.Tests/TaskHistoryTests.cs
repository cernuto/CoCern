using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Core;
using CoCern.Domain;
using CoCern.Storage;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Xunit;

namespace CoCern.Tests;

public sealed class TaskHistoryTests
{
    [Fact]
    public async Task Replay_tracks_only_committed_board_changes()
    {
        await using var host = new RelayHostFixture(disableDispatcher: true);
        var store = host.Services.GetRequiredService<SqliteStore>();
        var board = host.Services.GetRequiredService<IGrainFactory>().GetGrain<ITaskBoardGrain>(DomainBoard.Key);
        Task<RelayReply> Call(string operation, object args) =>
            board.ExecuteAsync(DomainBoard.Writer, operation, JsonSerializer.Serialize(args));
        Task<RelayReply> Claim() => Call(RelayTools.TaskClaim, new
        {
            repositoryId = "repo", taskId = "t", requestId = "take", expectedVersion = 1, sessionId = "worker", leaseSeconds = 600
        });
        async Task<JsonNode> Snapshot(string? instant = null)
        {
            var reply = await Call(RelayTools.TaskGet, new { repositoryId = "repo", taskId = "t", section = "replay", factKey = instant });
            Assert.True(reply.Ok, reply.Code);
            return JsonNode.Parse(reply.DataJson)!["snapshot"]!;
        }

        var created = await Call(RelayTools.TaskUpdate, new { repositoryId = "repo", taskId = "t", requestId = "create", expectedVersion = 0 });
        Assert.True(created.Ok, created.Code);
        var initial = await Snapshot();
        Assert.Equal(1L, initial["version"]!.GetValue<long>());
        Assert.Null(await store.ReadTaskHistoryAsync("repo", "other", "t"));
        store.ArchiveFault = () => throw new IOException("Injected after history write.");
        try { Assert.Equal(RelayErrorCodes.StorageFailure, (await Claim()).Code); }
        finally { store.ArchiveFault = null; }
        Assert.True(JsonNode.DeepEquals(initial, await Snapshot()));

        Assert.True((await Claim()).Ok);
        Assert.Equal("worker", (await Snapshot())["owner"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(initial, await Snapshot(initial["at"]!.GetValue<string>())));
        var timeline = await Call(RelayTools.TaskGet, new { repositoryId = "repo", taskId = "t", section = "timeline", factKey = "claim" });
        Assert.True(timeline.Ok, timeline.Code);
        Assert.Single(JsonNode.Parse(timeline.DataJson)!["items"]!.AsArray());
    }
}
