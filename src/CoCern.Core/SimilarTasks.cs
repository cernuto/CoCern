using CoCern.Contracts;

namespace CoCern.Core;

public sealed record TaskCandidate(string Board, string Id, string Status, string Title, string Detail);
public interface ITaskCandidateSource
{
    Task<IReadOnlyList<TaskCandidate>> TaskCandidatesAsync(string repositoryId, string? status, CancellationToken ct);
}

internal sealed record TaskMatch(TaskCandidate Task, double Score, string Reason);

/// <summary>Rank a bounded, freshly authorized task window. The cache can never supply candidates on its own.</summary>
internal sealed class SimilarTasks(ITaskCandidateSource source, ISentenceEmbeddings? embeddings)
{
    private sealed record Features(string[] Words, Dictionary<string, int> Counts, uint[] Sketch);
    private readonly Dictionary<string, Features> cache = new(StringComparer.Ordinal);
    private readonly Lock sync = new();

    private Features Describe(string text, bool remember = true)
    {
        if (remember)
            lock (sync)
                if (cache.TryGetValue(text, out var existing)) return existing;
        var counts = TextSimilarity.Terms(text).CountBy(w => w, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var words = counts.Keys.ToArray();
        var sketch = new uint[16];
        Array.Fill(sketch, uint.MaxValue);
        foreach (var word in words)
        {
            var hash = (uint)StringComparer.Ordinal.GetHashCode(word);
            for (var i = 0; i < sketch.Length; i++)
            {
                uint mixed = unchecked(hash + (uint)i * 0x9e3779b9u);
                mixed = unchecked((mixed ^ mixed >> 16) * 0x7feb352du);
                mixed = unchecked((mixed ^ mixed >> 15) * 0x846ca68bu);
                sketch[i] = Math.Min(sketch[i], mixed ^ mixed >> 16);
            }
        }
        var result = new Features(words, counts, sketch);
        if (!remember) return result;
        lock (sync)
        {
            if (cache.Count >= 2048) cache.Remove(cache.Keys.First());
            cache[text] = result;
        }
        return result;
    }

    private static int Agreement(Features left, Features right)
    {
        var count = 0;
        for (var i = 0; i < left.Sketch.Length; i++)
            if (left.Sketch[i] == right.Sketch[i]) count++;
        return count;
    }

    private static double Weighted(Features query, Features title, Dictionary<string, double> idf)
    {
        double dot = 0, x = 0, y = 0;
        foreach (var (word, count) in query.Counts)
        {
            var weight = (1 + Math.Log(count)) * idf[word];
            x += weight * weight;
            if (title.Counts.TryGetValue(word, out var other))
                dot += weight * (1 + Math.Log(other)) * idf[word];
        }
        foreach (var (word, count) in title.Counts)
        {
            var weight = (1 + Math.Log(count)) * idf[word];
            y += weight * weight;
        }
        return x == 0 || y == 0 ? 0 : dot / Math.Sqrt(x * y);
    }

    internal async Task<IReadOnlyList<TaskMatch>> FindAsync(string repository, string query, string? status,
        int limit, CancellationToken ct, string? board = null, string? exclude = null, string detail = "")
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var rows = await source.TaskCandidatesAsync(repository, status, ct);
        var candidates = rows.Where(t => (board is null || t.Board == board) && t.Id != exclude && t.Id != t.Title)
            .Select(t => (Task: t, Title: Describe(t.Title))).ToArray();
        if (candidates.Length == 0) return [];
        var input = Describe(query, remember: false);
        var extra = TextSimilarity.Tokens(detail);
        if (input.Words.Length == 0) return [];
        var idf = candidates.SelectMany(c => c.Title.Words).Concat(input.Words)
            .CountBy(word => word, StringComparer.Ordinal)
            .ToDictionary(k => k.Key, k => 1 + Math.Log((candidates.Length + 2.0) / (1 + k.Value)), StringComparer.Ordinal);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var vector = embeddings?.Enabled == true ? embeddings.Embed(query) : null;
        int cold = 6;
        var matches = new List<TaskMatch>();
        var typoCandidate = TextSimilarity.CanCorrect(query);
        // MinHash only prioritizes scarce cold inference slots. Never reject a possible match on a sketch alone.
        var ordered = vector is null ? candidates.AsEnumerable() : candidates.OrderByDescending(c => Agreement(input, c.Title));
        foreach (var (task, title) in ordered)
        {
            ct.ThrowIfCancellationRequested();
            double overlap = TextSimilarity.Overlap(input.Words, title.Words);
            double lexical = .6 * overlap + .4 * Weighted(input, title, idf);
            var reason = "shared title terms";
            if (typoCandidate && TextSimilarity.PlainWords(task.Title) && title.Words.Any(word => TextSimilarity.NearWord(query, word)))
            {
                lexical = Math.Max(lexical, overlap > 0 ? .8 : .55);
                if (overlap == 0) reason = "similar spelling";
            }
            else if (lexical < .65 && input.Words.Length <= 12 && title.Words.Length <= 12)
            {
                var fuzzy = TextSimilarity.Score(query, task.Title);
                if (fuzzy > lexical && fuzzy > overlap)
                {
                    lexical = fuzzy;
                    reason = "similar spelling";
                }
            }
            if (extra.Length > 0)
            {
                var context = TextSimilarity.Overlap(extra, TextSimilarity.Tokens(task.Detail));
                if (context >= .2)
                {
                    lexical = Math.Min(1, lexical + .2 * context);
                    reason = "title and task context";
                }
            }
            double score = lexical;
            if (vector is not null)
            {
                var other = embeddings!.Cached(task.Title);
                if (other is null && cold > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < 150)
                {
                    cold--;
                    other = embeddings.Embed(task.Title);
                }
                var cosine = TextSimilarity.Cosine(vector, other);
                if (cosine >= .66 && cosine > lexical)
                {
                    score = .9 * cosine + .1 * lexical;
                    reason = "local semantic match";
                }
            }
            if (score >= .43)
                matches.Add(new(task, score, reason));
        }
        return matches.OrderByDescending(m => m.Score).ThenBy(m => m.Task.Board, StringComparer.Ordinal)
            .ThenBy(m => m.Task.Id, StringComparer.Ordinal).Take(limit).ToArray();
    }
}
