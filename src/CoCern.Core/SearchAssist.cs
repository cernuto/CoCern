using System.Diagnostics;
using CoCern.Contracts;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;

namespace CoCern.Core;

/// <summary>Bounded additions to the existing Lucene query. The caller supplies only authorized candidates.</summary>
internal static class SearchAssist
{
    internal const string TypoReason = "Approximate spelling";

    // Never rewrite a path, identifier or numeric token. Require all content words on a fallback hit.
    internal static Query? Correction(Analyzer analyzer, IndexReader index, string query, bool noHits)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 8 || words.Any(word => !word.All(char.IsLetter) ||
            (!TextSimilarity.CanCorrect(word) && word.Length >= 5))) return null;
        var terms = DocQuery.Terms(analyzer, query);
        if (terms.Count is 0 or > 8) return null;
        var fallback = new BooleanQuery();
        var typo = false;
        foreach (var term in terms)
        {
            if (DocQuery.IsStopTerm(term)) continue;
            var body = new Term(DocQuery.Body, term);
            var title = new Term(DocQuery.Heading, term);
            var correct = TextSimilarity.CanCorrect(term) && (noHits || (index.DocFreq(body) == 0 && index.DocFreq(title) == 0));
            typo |= correct;
            Query Clause(Term field) => correct ? new FuzzyQuery(field, term.Length >= 9 ? 2 : 1, 1, 16, false) : new TermQuery(field);
            var any = new BooleanQuery();
            any.Add(Clause(title), Occur.SHOULD);
            any.Add(Clause(body), Occur.SHOULD);
            fallback.Add(any, Occur.MUST);
        }
        return typo ? fallback : null;
    }

    internal sealed class SemanticPass
    {
        private readonly ISentenceEmbeddings model;
        private readonly float[] queryVector;
        private readonly long started;
        private readonly TimeSpan budget;
        private int cold = 6;
        private int remaining = 512;

        private SemanticPass(ISentenceEmbeddings model, float[] queryVector, long started, TimeSpan budget) =>
            (this.model, this.queryVector, this.started, this.budget) = (model, queryVector, started, budget);

        internal static SemanticPass? Start(ISentenceEmbeddings? model, string query, TimeSpan? available = null)
        {
            if (model is not { Enabled: true } || available <= TimeSpan.Zero) return null;
            var elapsed = Stopwatch.GetTimestamp();
            var budget = TimeSpan.FromMilliseconds(150);
            if (available is { } timeout && timeout < budget) budget = timeout;
            return model.Embed(query) is { Length: > 0 } vector ? new(model, vector, elapsed, budget) : null;
        }

        internal bool More => remaining > 0 && Stopwatch.GetElapsedTime(started) < budget;

        internal float[]? Vector(string title, string body)
        {
            if (!More) return null;
            remaining--;
            var text = Sample(title, body);
            if (model.Cached(text) is { } known) return known;
            if (cold <= 0) return null;
            cold--;
            return model.Embed(text);
        }

        internal double Score(float[]? vector) => TextSimilarity.Cosine(queryVector, vector);
    }

    internal static string Sample(string title, string body)
    {
        static string Clip(string value, int max) => value.Length <= max ? value :
            value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
        return Clip(title, 160) + "\n" + Clip(body, 640);
    }
}
