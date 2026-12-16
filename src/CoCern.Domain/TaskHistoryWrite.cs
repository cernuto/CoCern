using System.Text.Json.Nodes;
using CoCern.Contracts;

namespace CoCern.Domain;

/// <summary>A single committed task revision. Only the separate history store retains these projections.</summary>
public sealed record TaskHistoryWrite(string RepositoryId, string TaskId, string? Transitions, string Snapshot)
{
    public string Merge(string? previous)
    {
        var document = previous is null ? new JsonObject() : JsonNode.Parse(previous)!.AsObject();
        if (Transitions is not null && JsonNode.Parse(Transitions) is JsonObject journal)
        {
            var events = (document["events"] ??= new JsonArray()).AsArray();
            if (journal["trimmed"]?.GetValue<bool>() == true) document["trimmed"] = true;
            if (journal["events"] is JsonArray changes)
                foreach (var item in changes) events.Add(item?.DeepClone());
            TaskJournal.Trim(document, events);
        }
        var frames = (document["frames"] ??= new JsonArray()).AsArray();
        frames.Add(JsonNode.Parse(Snapshot));
        while (frames.Count > RelayLimits.TaskHistorySnapshots)
        {
            frames.RemoveAt(0);
            document["expired"] = true;
        }
        return document.ToJsonString();
    }
}
