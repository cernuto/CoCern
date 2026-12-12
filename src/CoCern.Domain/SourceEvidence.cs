using System.Text.Json.Nodes;
using CoCern.Contracts;

namespace CoCern.Domain;

/// <summary>Shape of a committed source reference. Existence is checked separately at read time.</summary>
public static class SourceEvidence
{
    public static bool Valid(JsonObject source)
    {
        if (source.Any(p => p.Key is not ("commit" or "path" or "startLine" or "endLine"))
            || source["commit"] is not JsonValue sha || !sha.TryGetValue<string>(out var commit)
            || commit.Length is not (40 or 64) || !commit.All(char.IsAsciiHexDigit)) return false;
        if (!source.ContainsKey("path")) return source.Count == 1;
        if (source["path"] is not JsonValue file || !file.TryGetValue<string>(out var path)
            || path.Length is 0 or > RelayLimits.MaxDocPathLength || path.Any(char.IsControl)
            || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(s => s is "" or "." or "..")) return false;
        if (!source.ContainsKey("startLine")) return !source.ContainsKey("endLine");
        return source["startLine"] is JsonValue from && from.TryGetValue<int>(out var start) && start > 0
            && (!source.ContainsKey("endLine") || source["endLine"] is JsonValue to && to.TryGetValue<int>(out var end) && end >= start);
    }
}
