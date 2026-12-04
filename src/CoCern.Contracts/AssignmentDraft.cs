namespace CoCern.Contracts;

/// <summary>Suggests at most one question while a Manager is drafting an assignment.</summary>
public static class AssignmentDraft
{
    public static string? Question(string goal, string? target, string? acceptance)
    {
        var words = System.Text.RegularExpressions.Regex.Matches($"{goal} {target} {acceptance}".ToLowerInvariant(), @"[\p{L}\p{N}]+")
            .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        if (words.Overlaps(["verify", "test", "validate", "reproduce"]) &&
            words.Overlaps(["windows", "device", "android", "hardware", "board"]) &&
            !words.Overlaps(["physical", "simulated", "simulator", "emulator", "source", "mock", "real"]))
            return "Does acceptance require the physical device, or will a simulator or source inspection suffice?";
        if (words.Overlaps(["deploy", "publish", "rollout"]) && string.IsNullOrWhiteSpace(target) &&
            !words.Overlaps(["staging", "production", "local", "test", "development"]))
            return "Which environment should receive the change?";
        if (words.Overlaps(["improve", "optimize", "speed", "faster", "reduce"]) && string.IsNullOrWhiteSpace(acceptance) &&
            !goal.Any(char.IsDigit))
            return "What observable result would make this improvement complete?";
        return null;
    }
}
