using System.Globalization;
using System.Text.Json.Nodes;
using CoCern.Contracts;

namespace CoCern.Core;

/// <summary>Transient annotations on authorized read projections. No Git work happens inside a grain or a save.</summary>
internal static class SessionContextFreshness
{
    private static IEnumerable<JsonObject> Entries(JsonObject page) =>
        (page["hits"] ?? page["pinnedEntries"]) is JsonArray entries ? entries.OfType<JsonObject>() : [page];

    // Budget for the largest annotation before committing. A later change of date or branch must not hide a saved entry.
    public static JsonObject Reserve(JsonObject page)
    {
        foreach (var entry in Entries(page))
        {
            if (entry["source"] is not null)
            {
                entry["sourceStatus"] = "missing_commit_or_lines";
                entry["freshness"] = "unchanged_or_unknown";
            }
            if (entry["reopenIf"] is not null) entry["reconsideration"] = "watching_or_unknown";
        }
        return page;
    }

    public static async Task AnnotateAsync(JsonObject page, string repository, ISourceEvidenceReader? reader, CancellationToken cancellationToken)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var checks = new Dictionary<string, GitEvidenceCheck>(StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        foreach (var entry in Entries(page))
        {
            if (entry["source"] is JsonObject source)
            {
                var key = source.ToJsonString();
                if (!checks.TryGetValue(key, out var check))
                {
                    check = new("unavailable", "unknown");
                    if (reader is not null && checks.Count < SessionContextLimits.References && !budget.IsCancellationRequested)
                    {
                        try
                        {
                            check = await reader.CheckAsync(repository, source["commit"]!.GetValue<string>(), source["path"]!.GetValue<string>(),
                                source["startLine"]?.GetValue<int>(), source["endLine"]?.GetValue<int>(), budget.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                    }
                    checks.Add(key, check);
                }
                entry["sourceStatus"] = check.Status;
                entry["freshness"] = check.Freshness;
            }
            if (entry["reopenIf"] is not JsonObject rule) continue;
            var date = rule["onOrAfter"]?.GetValue<string>();
            var watch = rule["sourceChanged"]?.GetValue<bool>() == true;
            var state = entry["freshness"]?.GetValue<string>();
            entry["reconsideration"] = date is not null && string.CompareOrdinal(today, date) >= 0 || watch && state is "modified" or "deleted"
                ? "due" : watch && state != "unchanged" ? "unknown" : watch || date is not null ? "watching" : "manual";
        }
        cancellationToken.ThrowIfCancellationRequested();
    }
}
