namespace CoCern.Contracts;

/// <summary>Bounded comparisons for suggestions only. Never use scores to resolve identities or grant access.</summary>
public static class TextSimilarity
{
    public static string[] Tokens(string? text) => Terms(text).Distinct(StringComparer.Ordinal).ToArray();

    public static string[] Terms(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var words = new List<string>();
        var source = text.AsSpan(0, Math.Min(4096, text.Length));
        int start = 0;
        for (int i = 0; i <= source.Length && words.Count < 96; i++)
        {
            if (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) continue;
            if (i - start is >= 2 and <= 96)
            {
                var word = source[start..i].ToString().ToLowerInvariant();
                if (word is not ("a" or "an" or "and" or "are" or "at" or "by" or "for" or "from" or "in" or "of" or "on" or "or" or "the" or "to" or "with"))
                    words.Add(word);
            }
            start = i + 1;
        }
        return words.ToArray();
    }

    public static double Jaccard(string? left, string? right) => Overlap(Tokens(left), Tokens(right));

    public static double Overlap(string[] left, string[] right)
    {
        if (left.Length == 0 || right.Length == 0) return 0;
        int common = 0;
        foreach (var word in left)
            if (Array.IndexOf(right, word) >= 0) common++;
        return (double)common / (left.Length + right.Length - common);
    }

    public static bool CanCorrect(string? word)
    {
        if (word is not { Length: >= 5 and <= 32 }) return false;
        for (int i = 0; i < word.Length; i++)
            if (!char.IsLetter(word[i]) || (i > 0 && char.IsUpper(word[i]))) return false;
        return true;
    }

    public static bool PlainWords(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(w => w.All(char.IsLetter) && (w.Length < 5 || CanCorrect(w)));

    // Banded Levenshtein with a one-edit budget, or two for longer words.
    public static bool NearWord(string left, string right)
    {
        if (!CanCorrect(left) || !CanCorrect(right)) return false;
        var budget = Math.Min(left.Length, right.Length) >= 9 ? 2 : 1;
        if (Math.Abs(left.Length - right.Length) > budget) return false;
        Span<int> row = stackalloc int[33];
        for (int j = 0; j <= right.Length; j++) row[j] = j;
        for (int i = 1; i <= left.Length; i++)
        {
            int first = Math.Max(1, i - budget), last = Math.Min(right.Length, i + budget);
            int previous = row[first - 1];
            row[first - 1] = first == 1 ? i : budget + 1;
            if (last == i + budget) row[last] = budget + 1;
            int best = budget + 1;
            for (int j = first; j <= last; j++)
            {
                int old = row[j];
                int substitution = char.ToUpperInvariant(left[i - 1]) == char.ToUpperInvariant(right[j - 1]) ? 0 : 1;
                row[j] = Math.Min(previous + substitution, 1 + Math.Min(old, row[j - 1]));
                previous = old;
                best = Math.Min(best, row[j]);
            }
            if (best > budget) return false;
        }
        return row[right.Length] <= budget;
    }

    public static double Score(string? left, string? right)
    {
        var a = Tokens(left);
        var b = Tokens(right);
        double exact = Overlap(a, b);
        if (exact >= 1 || a.Length == 0 || b.Length == 0 || a.Length > 16 || b.Length > 16 ||
            !PlainWords(left) || !PlainWords(right)) return exact;
        // Reserve exact pairs first. Do not match one word to multiple spellings.
        var rest = new HashSet<string>(b, StringComparer.Ordinal);
        int common = 0;
        foreach (var word in a)
            if (rest.Remove(word)) common++;
        int close = 0;
        foreach (var word in a)
        {
            if (Array.IndexOf(b, word) >= 0) continue;
            foreach (var other in rest)
            {
                if (!NearWord(word, other)) continue;
                rest.Remove(other);
                close++;
                break;
            }
        }
        return (common + .7 * close) / (a.Length + b.Length - common - close);
    }

    public static double Cosine(float[]? left, float[]? right)
    {
        if (left is null || right is null || left.Length == 0 || left.Length != right.Length) return 0;
        double dot = 0, x = 0, y = 0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += (double)left[i] * right[i];
            x += (double)left[i] * left[i];
            y += (double)right[i] * right[i];
        }
        var score = dot / Math.Sqrt(x * y);
        return double.IsFinite(score) ? Math.Clamp(score, 0, 1) : 0;
    }
}
