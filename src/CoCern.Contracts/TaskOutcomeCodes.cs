namespace CoCern.Contracts;

/// <summary>Descriptive labels only. A result never changes workflow eligibility or releases a claim.</summary>
public static class TaskOutcomeCodes
{
    public static readonly IReadOnlyList<string> Outcomes = Array.AsReadOnly<string>(
        ["completed", "already_satisfied", "correctly_stopped", "requires_clarification", "partial", "incorrect_completion", "failed"]);

    public static readonly IReadOnlyList<string> Corrections = Array.AsReadOnly<string>(
        ["accepted_unchanged", "minor_corrections", "significant_rework", "reopened_regression", "reverted", "abandoned", "unassessed"]);

    public static bool ValidReport(string state, string? outcome) => outcome switch
    {
        "completed" or "already_satisfied" => state == "completed",
        "correctly_stopped" or "requires_clarification" or "failed" => state == "blocked",
        "partial" or "incorrect_completion" => state is "ready" or "blocked",
        _ => false
    };
}
