using System.Data.Common;
using CoCern.Contracts.Dashboard;

namespace CoCern.Storage;

/// <summary>Advisory replay over the newest foreground observations already read for Live efficiency.</summary>
internal sealed class IncidentSignals
{
    private const int MaxSignals = 10_000;
    private const int MaxGroups = 16;
    private const int MaxTasks = 5;
    private const string UsageWarning = "High relay usage without a task update";
    private readonly List<Signal> samples = [];
    private bool truncated;

    private sealed record Signal(DateTimeOffset At, string Repository, string Session, string Tool, string Kind,
        string Code, string? Target, bool Ok, string? State, long Tokens)
    {
        public bool Pickup => Kind == "pickup_context";
        public bool Milestone => Ok && Kind == "call" && Tool is "action_report" or "task_update";
        public string Error => Tool + " · " + Code;
    }

    // Columns come from the existing time-indexed efficiency query. Keep no messages, request bodies or credentials.
    internal void Observe(DbDataReader row)
    {
        if ((!row.IsDBNull(7) && row.GetInt64(7) != 0) || row.IsDBNull(2) || row.IsDBNull(12)) return;
        var kind = row.GetString(10);
        var code = row.GetString(12);
        if (kind is not ("call" or "task_blocker" or "task_handoff") &&
            !(kind == "pickup_context" && code.StartsWith("pickup:", StringComparison.Ordinal))) return;
        var tool = row.IsDBNull(9) ? "" : row.GetString(9);
        if (tool is "check_inbox" or "event_wait" or "get_status" or "claim_renew" || code == "Canceled") return;
        var repository = row.GetString(1);
        var session = row.GetString(2);
        if (repository.Length == 0 || session.Length == 0) return;
        if (samples.Count == MaxSignals) { truncated = true; return; }
        var target = row.IsDBNull(13) ? null : row.GetString(13);
        // Private chat and context targets are never returned to the dashboard.
        if (target?.StartsWith("task:", StringComparison.Ordinal) != true) target = null;
        var tokens = (row.IsDBNull(5) ? 0 : row.GetInt64(5)) + (row.IsDBNull(6) ? 0 : row.GetInt64(6));
        samples.Add(new(new DateTimeOffset(row.GetInt64(0), TimeSpan.Zero), repository, session,
            tool, kind, code, target, row.GetInt64(11) != 0, row.IsDBNull(14) ? null : row.GetString(14), tokens));
    }

    private sealed class Episode(Signal first, string cause)
    {
        public Signal First { get; } = first;
        public string Cause { get; } = cause;
        public DateTimeOffset Last { get; set; } = first.At;
        public int Count { get; set; } = 1;
        public DateTimeOffset? Recovered { get; private set; }
        public string Observation { get; private set; } = "";
        public void Recover(DateTimeOffset at, string observation)
        {
            Recovered = at;
            Observation = observation;
        }
        public bool Checkpoint { get; set; }
        public bool Handoff { get; set; }
        public bool HandoffObserved { get; set; }
        public bool TransferObserved { get; set; }
        public bool Alternating { get; set; }
        public void Repeat(Signal signal)
        {
            Last = signal.At;
            Count++;
        }
    }

    private sealed class Shadow(string name)
    {
        private int consistent, counter, pending;
        public void Add(bool? evidence)
        {
            if (evidence == true) consistent++;
            else if (evidence == false) counter++;
            else pending++;
        }
        public DashboardShadowRule Result() => new(name, consistent, counter, pending);
    }

    internal DashboardIncidentReport Summarize(DateTimeOffset now)
    {
        var episodes = new List<Episode>();
        // Calls and their markers share a timestamp. The handoff snapshot was produced
        // by the same update, so treat it as evidence before closing the prior episode.
        var ordered = samples.AsEnumerable().Reverse().OrderBy(s => s.At)
            .ThenBy(s => s.Kind == "task_handoff" ? 0 : 1).ToArray();
        foreach (var lane in ordered.GroupBy(s => (s.Repository, s.Target, Chat: s.Target is null ? s.Session : null)))
            InspectLane(lane, episodes, now);
        foreach (var chat in ordered.GroupBy(s => (s.Repository, s.Session)))
            InspectSpend(chat, episodes);

        var duplicate = new Shadow("Group repeated incidents");
        var checkpoint = new Shadow("Suggest a checkpoint");
        var handoff = new Shadow("Suggest handoff or reassignment");
        var groups = new List<DashboardIncident>();
        var latestOpen = new Dictionary<(string Repository, string Cause), Episode>();
        foreach (var group in episodes.GroupBy(e => (e.First.Repository, e.Cause)))
        {
            var open = group.Count(e => e.Recovered is null);
            if (open > 0) latestOpen[group.Key] = group.Where(e => e.Recovered is null).MaxBy(e => e.First.At)!;
            var count = group.Count();
            if (count > 1) duplicate.Add(open == count ? null : open == 0);
            foreach (var episode in group)
            {
                if (episode.Checkpoint) checkpoint.Add(episode.HandoffObserved ? true :
                    episode.Recovered.HasValue ? false : null);
                if (episode.Handoff) handoff.Add(episode.TransferObserved ? true : episode.Recovered.HasValue ? false : null);
            }
            var tasks = group.OrderBy(e => e.Recovered.HasValue).ThenByDescending(e => e.Last)
                .Select(e => TaskExample(e.First)).OfType<DashboardIncidentTask>().Distinct().ToArray();
            var recommendation = open == 0 ? "Recovery observed" :
                group.Any(e => e.Recovered is null && e.Alternating) ? "Alternating failures · consider a handoff" :
                group.Any(e => e.Recovered is null && e.Handoff) ? "Consider a handoff or reassignment" :
                group.Any(e => e.Recovered is null && e.Checkpoint && e.Count >= 3) ? "Repeated failure · checkpoint and change approach" :
                group.Any(e => e.Recovered is null && e.Checkpoint) ? "Save a checkpoint" :
                "Check the affected operation before retrying";
            groups.Add(new(group.Key.Repository, group.Key.Cause, recommendation, group.Sum(e => e.Count), open,
                group.Select(e => e.First.Session).Distinct().Count(), tasks.Length, group.Min(e => e.First.At),
                group.Max(e => e.Last), open == 0 ? group.Max(e => e.Recovered) : null, tasks.Take(MaxTasks).ToArray()));
        }
        return new(samples.Count, truncated, groups.Count,
            groups.OrderByDescending(g => g.Open > 0).ThenByDescending(g => g.Occurrences).ThenByDescending(g => g.LastSeen)
                .Take(MaxGroups).Select(g => latestOpen.TryGetValue((g.RepositoryId, g.Cause), out var current)
                    ? g with { Recoveries = EarlierRecoveries(current, episodes) } : g).ToArray(),
            [duplicate.Result(), checkpoint.Result(), handoff.Result()]);
    }

    // Only compare the displayed groups. A matching failure code or tool is context, never a retry instruction.
    private static DashboardRecoveryExample[] EarlierRecoveries(Episode current, List<Episode> episodes)
    {
        int Match(Episode other)
        {
            if (other.Cause == current.Cause) return 3;
            if (current.First.Kind != "call" || other.First.Kind != "call" ||
                other.Cause == UsageWarning || current.Cause == UsageWarning) return 0;
            if (current.First.Code.Length > 0 && other.First.Code == current.First.Code) return 2;
            return current.First.Tool.Length > 0 && other.First.Tool == current.First.Tool ? 1 : 0;
        }
        return episodes.Where(e => e.First.Repository == current.First.Repository && e.Recovered < current.First.At)
            .Select(e => (Episode: e, Rank: Match(e))).Where(m => m.Rank > 0)
            .OrderByDescending(m => m.Rank).ThenByDescending(m => m.Episode.Recovered).Take(2)
            .Select(m => new DashboardRecoveryExample(m.Rank switch { 3 => "Same cause", 2 => "Same failure code", _ => "Same tool" },
                m.Episode.Cause, m.Episode.Recovered!.Value, m.Episode.Observation, TaskExample(m.Episode.First))).ToArray();
    }

    private static DashboardIncidentTask? TaskExample(Signal first)
    {
        if (first.Target is null) return null;
        var parts = first.Target[5..].Split('/');
        if (parts.Length != 3 || Uri.UnescapeDataString(parts[0]) != first.Repository || parts[1].Length == 0 || parts[2].Length == 0)
            return null;
        return new(Uri.UnescapeDataString(parts[1]), Uri.UnescapeDataString(parts[2]));
    }

    private sealed class Streak
    {
        private readonly Queue<string> errors = new();
        private int repeats;
        private string? previous;
        public void Record(Signal s, Episode episode)
        {
            repeats = s.Error == previous ? repeats + 1 : 1;
            previous = s.Error;
            if (errors.Count == 6) errors.Dequeue();
            errors.Enqueue(s.Error);
            if (errors.Count == 6)
            {
                var seq = errors.ToArray();
                episode.Alternating |= seq[0] != seq[1] && seq.AsSpan(0, 4).SequenceEqual(seq.AsSpan(2, 4));
            }
            episode.Checkpoint |= repeats >= 3 || episode.Alternating;
            episode.Handoff |= repeats >= 6 || episode.Alternating;
        }
    }

    private static void InspectLane(IEnumerable<Signal> lane, List<Episode> episodes, DateTimeOffset now)
    {
        var errors = new Dictionary<(string Chat, string Tool), Dictionary<string, Episode>>();
        var streaks = new Dictionary<string, Streak>();
        var blockers = new Dictionary<(string Chat, string Cause), Episode>();
        foreach (var s in lane)
        {
            if (s.Kind == "task_blocker")
            {
                var cause = (s.Session, s.Code);
                if (blockers.TryGetValue(cause, out var blocker)) blocker.Repeat(s);
                else
                {
                    blockers[cause] = blocker = new(s, "Blocked · " + s.Code);
                    episodes.Add(blocker);
                }
                continue;
            }
            if (s.Kind == "task_handoff" || s.Pickup)
            {
                foreach (var active in errors.Values.SelectMany(map => map.Values).Concat(blockers.Values))
                {
                    // A move before the threshold cannot count as a response to the suggestion.
                    if (active.First.Kind == "task_blocker")
                        active.Handoff |= s.At - active.First.At >= TimeSpan.FromMinutes(30);
                    var transferred = s.Pickup && s.Session != active.First.Session;
                    if (transferred && active.Handoff) active.TransferObserved = true;
                    if (active.Checkpoint && (transferred || !s.Pickup && s.Session == active.First.Session))
                        active.HandoffObserved = true;
                }
                continue;
            }
            var key = (s.Session, s.Tool);
            if (s.Ok)
            {
                streaks.Remove(s.Session);
                if (errors.Remove(key, out var resolved))
                    foreach (var prior in resolved.Values) prior.Recover(s.At, "The same tool succeeded");
                if (s.State is "ready" or "completed")
                {
                    foreach (var prior in blockers.Values)
                    {
                        prior.Handoff |= s.At - prior.First.At >= TimeSpan.FromMinutes(30);
                        prior.Recover(s.At, s.State == "ready" ? "The task returned to ready" : "The task completed");
                    }
                    blockers.Clear();
                }
                if (s.State == "completed")
                {
                    foreach (var e in errors.Values.SelectMany(map => map.Values)) e.Recover(s.At, "The task completed");
                    errors.Clear();
                    streaks.Clear();
                }
                continue;
            }
            if (!errors.TryGetValue(key, out var causes)) errors[key] = causes = new();
            if (!causes.TryGetValue(s.Code, out var episode))
            {
                causes[s.Code] = episode = new(s, s.Error);
                episodes.Add(episode);
            }
            else episode.Repeat(s);
            if (!streaks.TryGetValue(s.Session, out var streak)) streaks[s.Session] = streak = new();
            streak.Record(s, episode);
        }
        foreach (var prior in blockers.Values) prior.Handoff |= now - prior.First.At >= TimeSpan.FromMinutes(30);
    }

    private static void InspectSpend(IEnumerable<Signal> chat, List<Episode> episodes)
    {
        var calls = 0;
        long tokens = 0;
        Episode? warning = null;
        foreach (var signal in chat)
        {
            if (signal.Milestone || signal.Kind == "task_handoff")
            {
                if (warning is not null)
                {
                    warning.HandoffObserved = signal.Kind == "task_handoff";
                    warning.Recover(signal.At, warning.HandoffObserved ? "A handoff was recorded" : "A milestone was recorded");
                }
                warning = null;
                calls = 0;
                tokens = 0;
                continue;
            }
            if (signal.Kind != "call" || warning is not null) continue;
            calls++;
            tokens += signal.Tokens;
            if (calls < 8 || tokens < 12_000) continue;
            warning = new(signal with { Target = null }, UsageWarning) { Checkpoint = true };
            episodes.Add(warning);
        }
    }
}
