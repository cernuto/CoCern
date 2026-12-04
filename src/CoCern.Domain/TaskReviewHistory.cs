using System.Text.Json.Nodes;
using CoCern.Domain.State;

namespace CoCern.Domain;

internal static class TaskReviewHistory
{
    internal const string Packets = "reviewPackets";
    internal const string Findings = "reviewFindings";
    private const int Limit = 32;

    internal static bool IsCommit(JsonNode? value) => TaskDashboardSummary.String(value) is { Length: 40 or 64 } sha && sha.All(char.IsAsciiHexDigit);

    internal static string Capture(BoardTask task, JsonObject review, string? reviewer, string at, string source)
    {
        var commit = TaskDashboardSummary.String(review["commit"])!.ToLowerInvariant();
        var baseCommit = TaskDashboardSummary.String(review["baseCommit"])?.ToLowerInvariant();
        var packets = task.Json[Packets] as JsonArray ?? new JsonArray();
        if (packets.Parent is null) task.Json[Packets] = packets;
        var ordinal = packets.LastOrDefault()?["ordinal"]?.GetValue<long>() + 1 ?? 1;
        var id = $"r{ordinal}";
        if (packets.Count == Limit) packets.RemoveAt(0);
        packets.Add(new JsonObject
        {
            ["id"] = id, ["ordinal"] = ordinal, ["commit"] = commit, ["baseCommit"] = baseCommit, ["reviewer"] = reviewer,
            ["recordedAt"] = at, ["source"] = source, ["conclusion"] = review["conclusion"]?.DeepClone()
        });
        return id;
    }

    internal static IEnumerable<JsonObject> History(BoardTask task)
    {
        foreach (var finding in (task.Json[Findings] as JsonArray)?.OfType<JsonObject>().Reverse() ?? []) yield return finding;
        foreach (var packet in (task.Json[Packets] as JsonArray)?.OfType<JsonObject>().Reverse() ?? []) yield return packet;
        foreach (var packet in LegacyPackets(task)) yield return packet;
    }

    internal static void PreservePreviousWorkflow(BoardTask task)
    {
        if (LegacyWorkflow(task) is { } packet) task.Json[Packets] = new JsonArray(packet);
    }

    private static JsonObject? LegacyWorkflow(BoardTask task)
    {
        if (task.Json[Packets] is not null || task.Workflow is not { State: "completed" } workflow ||
            !IsCommit(workflow.Json[WorkflowRecord.ReviewCommitKey])) return null;
        var commit = TaskDashboardSummary.String(workflow.Json[WorkflowRecord.ReviewCommitKey])!.ToLowerInvariant();
        return new JsonObject { ["id"] = "legacy-workflow-" + commit, ["commit"] = commit,
            ["recordedAt"] = task.Json[BoardTask.CompletedAtKey]?.DeepClone(),
            ["reviewer"] = task.Json[BoardTask.LastReviewerSessionKey]?.DeepClone(), ["source"] = "Historical completed workflow" };
    }

    private static IEnumerable<JsonObject> LegacyPackets(BoardTask task)
    {
        if (LegacyWorkflow(task) is { } legacy) yield return legacy;
        foreach (var report in task.ReportsIfAny?.OfType<JsonObject>().Reverse() ?? [])
        {
            if (report["review"] is not JsonObject review || report["reviewPacketId"] is not null || !IsCommit(review["commit"])) continue;
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(report.ToJsonString()));
            yield return new JsonObject
            {
                ["id"] = "legacy-" + Convert.ToHexStringLower(hash), ["commit"] = TaskDashboardSummary.String(review["commit"])!.ToLowerInvariant(),
                ["recordedAt"] = report["at"]?.DeepClone(), ["reviewer"] = report["sessionId"]?.DeepClone(),
                ["source"] = "Historical review report", ["conclusion"] = review["conclusion"]?.DeepClone()
            };
        }
    }

    internal static JsonObject? Packet(BoardTask task, string id) =>
        (task.Json[Packets] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(p => (string?)p["id"] == id)
        ?? (task.Json[Findings] as JsonArray)?.OfType<JsonObject>().Select(f => f["packet"] as JsonObject)
            .FirstOrDefault(p => (string?)p?["id"] == id)
        ?? LegacyPackets(task).FirstOrDefault(p => (string?)p["id"] == id);

    internal static string? AddFinding(BoardTask task, JsonObject input, string reporter, DateTimeOffset now)
    {
        var id = TaskDashboardSummary.String(input["id"]);
        var packetId = TaskDashboardSummary.String(input["packetId"]);
        var presence = TaskDashboardSummary.String(input["presence"]);
        var evidence = TaskDashboardSummary.String(input["evidence"]);
        var description = TaskDashboardSummary.String(input["description"]);
        if (id is null or { Length: 0 or > 100 } || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            || packetId is null || presence is not ("present" or "absent" or "uncertain")
            || string.IsNullOrWhiteSpace(evidence) || evidence.Length > 1024
            || string.IsNullOrWhiteSpace(description) || description.Length > 512) return "Invalid finding fields";
        if (Packet(task, packetId) is not { } packet) return "Unknown review packet on this task";
        var findings = task.Json[Findings] as JsonArray ?? new JsonArray();
        if (findings.OfType<JsonObject>().FirstOrDefault(f => (string?)f["findingId"] == id) is { } existing)
            return (string?)existing["packet"]?["id"] == packetId && (string?)existing["presence"] == presence
                && (string?)existing["evidence"] == evidence && (string?)existing["description"] == description ? null : "Finding ID already records different evidence";
        if (findings.Count >= Limit) return "Finding history is full";
        if (findings.Parent is null) task.Json[Findings] = findings;
        findings.Add(new JsonObject { ["findingId"] = id, ["packet"] = packet.DeepClone(), ["presence"] = presence,
            ["description"] = description, ["evidence"] = evidence, ["reporter"] = reporter, ["recordedAt"] = now.ToString("O") });
        return null;
    }
}
