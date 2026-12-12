using System.Text.Json.Nodes;
using CoCern.Domain;

namespace CoCern.Core;

/// <summary>Git access only after repository and participant checks. These observations are never persisted as proof.</summary>
internal sealed class TaskEvidenceTools(ISourceEvidenceReader? reader)
{
    private static string? Field(JsonNode? node, string key) =>
        node?[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    internal async Task<RelayReply?> ResolveQueryAsync(JsonObject args, CancellationToken ct)
    {
        if (Field(args, "section") != "why") return null;
        var key = Field(args, "factKey");
        if (string.IsNullOrWhiteSpace(key) || args.ContainsKey("taskId")) return Replies.Error("InvalidArguments");
        if (key.Length is 40 or 64 && key.All(char.IsAsciiHexDigit)) return null;
        int? line = null;
        if (key.LastIndexOf(':') is var colon && colon >= 0)
        {
            if (!int.TryParse(key.AsSpan(colon + 1), out var n) || n < 1) return Replies.Error("InvalidArguments");
            line = n;
            key = key[..colon];
        }
        if (reader is null) return Replies.Error("Unavailable");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var sha = await reader.LastCommitAsync(Field(args, "repositoryId")!, key, line, budget.Token);
            if (sha is null) return Replies.Error("Unavailable", new { reason = "Cannot resolve that path or line on the registered branch." });
            args["factKey"] = sha;
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Replies.Error("Unavailable"); }
    }

    internal async Task<RelayReply> EnrichAsync(JsonObject args, RelayReply reply, CancellationToken ct)
    {
        var section = Field(args, "section");
        if (section is not ("conflicts" or "dashboardEvidence" or "evidence")) return reply;
        var data = JsonNode.Parse(reply.DataJson)!.AsObject();
        var repo = Field(args, "repositoryId")!;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        if (section == "conflicts") return await CompareAsync(repo, data, args, budget.Token, ct);
        foreach (var item in data["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var criterion = section == "dashboardEvidence" ? item["criterion"] as JsonObject : item;
            if (criterion is null) continue;
            var check = new GitEvidenceCheck("unavailable", "unknown");
            if (criterion["source"] is not JsonObject source) continue;
            if (reader is not null && !budget.IsCancellationRequested)
            {
                try
                {
                    check = await reader.CheckAsync(repo, Field(source, "commit")!, Field(source, "path"),
                        source["startLine"]?.GetValue<int>(), source["endLine"]?.GetValue<int>(), budget.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            criterion["sourceStatus"] = check.Status;
            criterion["freshness"] = check.Freshness;
            criterion["needsReview"] = check.Status != "confirmed" || check.Freshness is "modified" or "deleted" ||
                Field(criterion, "reportedSupport") is "partial" or "unsupported";
        }
        ct.ThrowIfCancellationRequested();
        return reply with { DataJson = data.ToJsonString() };
    }

    private async Task<RelayReply> CompareAsync(string repo, JsonObject data, JsonObject args, CancellationToken budget, CancellationToken ct)
    {
        var sets = new List<(string Id, HashSet<string> Paths, bool Truncated)>();
        var unavailable = new List<string>();
        foreach (var range in data["ranges"]!.AsArray())
        {
            var id = Field(range, "taskId")!;
            if (reader is not null && !budget.IsCancellationRequested)
            {
                try
                {
                    var diff = await reader.ChangesAsync(repo, Field(range, "baseCommit")!, Field(range, "commit"), Field(range, "branch"), budget);
                    if (diff.Available)
                    {
                        sets.Add((id, new HashSet<string>(diff.Paths, StringComparer.Ordinal), diff.Truncated));
                        continue;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            unavailable.Add(id);
        }
        ct.ThrowIfCancellationRequested();
        var pairs = new List<JsonObject>();
        const int exampleLimit = 5;
        List<string> examples = [with(capacity: exampleLimit)];
        for (var i = 0; i < sets.Count; i++)
        {
            var first = sets[i];
            for (var j = i + 1; j < sets.Count; j++)
            {
                var second = sets[j];
                var (smaller, larger) = first.Paths.Count <= second.Paths.Count
                    ? (first.Paths, second.Paths) : (second.Paths, first.Paths);
                examples.Clear();
                var shared = 0;
                foreach (var path in smaller)
                {
                    if (!larger.Contains(path)) continue;
                    shared++;
                    // Count every match but retain only the first five in ordinal order.
                    if (examples.Count == exampleLimit && string.CompareOrdinal(path, examples[^1]) >= 0) continue;
                    if (examples.Count == exampleLimit) examples.RemoveAt(exampleLimit - 1);
                    examples.Insert(~examples.BinarySearch(path, StringComparer.Ordinal), path);
                }
                if (shared == 0) continue;
                var paths = new JsonArray();
                foreach (var path in examples) paths.Add(path);
                pairs.Add(new JsonObject
                {
                    ["taskId"] = first.Id, ["otherTaskId"] = second.Id, ["shared"] = shared,
                    ["paths"] = paths, ["partial"] = first.Truncated || second.Truncated,
                    ["pathJaccard"] = Math.Round((double)shared / (first.Paths.Count + second.Paths.Count - shared), 3)
                });
            }
        }
        var page = Replies.Page(pairs.OrderByDescending(p => p["shared"]!.GetValue<int>()), args);
        var result = JsonNode.Parse(page.DataJson)!.AsObject();
        result["boardRevision"] = data["boardRevision"]?.DeepClone();
        result["summary"] = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            active = data["active"], eligible = data["eligible"], compared = sets.Count, unavailable,
            incomplete = sets.Where(x => x.Truncated).Select(x => x.Id)
        });
        return page with { DataJson = result.ToJsonString() };
    }
}
