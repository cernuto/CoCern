using System.Text.Json.Nodes;
using CoCern.Domain;
using CoCern.Domain.State;
using Xunit;

namespace CoCern.Tests;

public sealed class ReviewFindingRetentionTests
{
    [Fact]
    public void Replaying_a_finding_preserves_its_original_packet_after_rollover_and_archive()
    {
        var task = new BoardTask(new JsonObject { ["taskId"] = "t", ["version"] = 4 });
        var now = DateTimeOffset.UnixEpoch;
        var baseline = new string('a', 40);
        var commit = new string('b', 40);
        var review = new JsonObject { ["baseCommit"] = baseline, ["commit"] = commit };
        var packetId = TaskReviewHistory.Capture(task, review, "reviewer", now.ToString("O"), "Completed review workflow");
        var finding = new JsonObject { ["id"] = "defect-7", ["packetId"] = packetId, ["presence"] = "present",
            ["description"] = "Incorrect retry count", ["evidence"] = "PR #17, retry branch" };
        Assert.Null(TaskReviewHistory.AddFinding(task, finding, "investigator", now));
        for (var round = 0; round < 32; round++)
            TaskReviewHistory.Capture(task, review, "later-reviewer", now.ToString("O"), "Later review");
        Assert.Null(TaskReviewHistory.AddFinding(task, finding, "another-session", now.AddDays(1)));
        finding["presence"] = "uncertain";
        Assert.NotNull(TaskReviewHistory.AddFinding(task, finding, "another-session", now.AddDays(1)));
        var recorded = Assert.Single(task.Json[TaskReviewHistory.Findings]!.AsArray());
        Assert.Equal("investigator", (string?)recorded!["reporter"]);
        var reply = ArchivedTasks.Read(new JsonObject { ["section"] = "reviewPacket", ["factKey"] = packetId }, task.Json.ToJsonString());
        Assert.True(reply.Ok);
        var archived = JsonNode.Parse(reply.DataJson)!;
        Assert.Equal(baseline, (string?)archived["baseCommit"]);
        Assert.Equal(commit, (string?)archived["commit"]);
        Assert.Equal("reviewer", (string?)archived["reviewer"]);
    }
}
