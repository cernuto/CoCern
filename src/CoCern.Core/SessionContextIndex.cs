using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using Lucene.Net.Analysis;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Highlight;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using Lucene.Net.Util;
using static CoCern.Domain.JsonFields;

namespace CoCern.Core;

/// <summary>Disposable derived index, following DocSearchIndex; persisted entries remain the authority.</summary>
public sealed class SessionContextIndex : IDisposable
{
    private readonly RAMDirectory directory = new();
    private readonly Analyzer analyzer = new ApiDocAnalyzer();
    private readonly IndexWriter writer;
    private readonly ITokenCounter tokens;
    private readonly Dictionary<string, long> versions = new(StringComparer.Ordinal);
    private long revision = -1;

    private readonly ISentenceEmbeddings? embeddings;
    private readonly Dictionary<string, string[]> fingerprints = new(StringComparer.Ordinal);

    public SessionContextIndex(ITokenCounter tokens, ISentenceEmbeddings? embeddings = null)
    {
        this.tokens = tokens;
        this.embeddings = embeddings;
        writer = new(directory, new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer) { Similarity = new BM25Similarity(), OpenMode = OpenMode.CREATE });
    }

    public void Apply(SessionContextState state)
    {
        if (revision == state.Revision) return;
        foreach (var old in versions.Keys.Where(id => !state.Entries.ContainsKey(id)).ToArray())
        {
            writer.DeleteDocuments(new Term("entry", old));
            versions.Remove(old);
            fingerprints.Remove(old);
        }
        foreach (var item in state.Entries)
        {
            var entry = item.Value!.AsObject();
            var version = Number(entry, "version");
            if (versions.TryGetValue(item.Key, out var indexed) && indexed == version) continue;
            writer.DeleteDocuments(new Term("entry", item.Key));
            var part = 0;
            foreach (var text in Parts(Text(entry, "text"), tokens))
            {
                writer.AddDocument(new Document
                {
                    new StringField("entry", item.Key, Field.Store.YES), new StoredField("part", (part++).ToString(CultureInfo.InvariantCulture)),
                    new TextField(DocQuery.Heading, Text(entry, "title"), Field.Store.NO), new TextField(DocQuery.Body, text, Field.Store.YES)
                });
            }
            fingerprints[item.Key] = CoCern.Contracts.TextSimilarity.Tokens(SearchAssist.Sample(Text(entry, "title"), Text(entry, "text")));
            versions[item.Key] = version;
        }
        writer.Flush(false, true);
        writer.ForceMergeDeletes();
        revision = state.Revision;
    }

    public JsonObject Search(SessionContextState state, string query, int limit)
    {
        var hits = new JsonArray();
        var result = new JsonObject { ["contextId"] = state.ContextId, ["revision"] = state.Revision, ["encoding"] = tokens.Encoding, ["hits"] = hits };
        if (DocQuery.Parse(analyzer, query) is not { } parsed) return result;
        using var reader = writer.GetReader(true);
        var searcher = new IndexSearcher(reader) { Similarity = new BM25Similarity() };
        var highlighter = new Highlighter(new SimpleHTMLFormatter("[", "]"), new QueryScorer(parsed, DocQuery.Body)) { TextFragmenter = new SimpleFragmenter(320) };
        var lexical = searcher.Search(parsed, Math.Max(1, reader.MaxDoc)).ScoreDocs;
        var ranked = lexical.ToDictionary(hit => hit.Doc, hit => (Score: hit.Score, Reason: (string?)null));
        var baseline = lexical.FirstOrDefault()?.Score ?? 1f;
        if (SearchAssist.Correction(analyzer, reader, query, lexical.Length == 0) is { } fallback)
        {
            foreach (var hit in searcher.Search(fallback, Math.Max(1, reader.MaxDoc)).ScoreDocs)
                ranked[hit.Doc] = (Math.Max(hit.Score, ranked.GetValueOrDefault(hit.Doc).Score), SearchAssist.TypoReason);
        }
        if (SearchAssist.SemanticPass.Start(embeddings, query) is { } pass)
        {
            // Live Lucene IDs only. The first lexical hits get first use of the bounded inference budget.
            var all = searcher.Search(new MatchAllDocsQuery(), 512).ScoreDocs;
            foreach (var number in ranked.Keys.ToArray().Concat(all.Select(x => x.Doc)).Distinct())
            {
                if (!pass.More) break;
                var stored = searcher.Doc(number);
                if (state.Entries[stored.Get("entry")] is not JsonObject item) continue;
                var score = pass.Score(pass.Vector(Text(item, "title"), stored.Get(DocQuery.Body)));
                if (ranked.TryGetValue(number, out var existing))
                {
                    if (score >= .45) ranked[number] = (existing.Score * (1 + (float)score * .25f),
                        $"{existing.Reason ?? "BM25"} + semantic {score:P0}");
                }
                else if (score >= .55) ranked[number] = (baseline * (float)score * .75f, $"Semantic {score:P0}");
            }
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (number, scored) in ranked.OrderByDescending(i => i.Value.Score).ThenBy(i => i.Key))
        {
            var doc = searcher.Doc(number);
            var id = doc.Get("entry");
            if (!seen.Add(id) || state.Entries[id] is not JsonObject entry) continue;
            var body = doc.Get(DocQuery.Body);
            var snippet = highlighter.GetBestFragment(analyzer, DocQuery.Body, body) ?? body;
            snippet = Prefix(snippet, SessionContextLimits.SnippetTokens, tokens);
            var hit = new JsonObject
            {
                ["entryId"] = id, ["version"] = Number(entry, "version"), ["kind"] = Text(entry, "kind"), ["title"] = Text(entry, "title"),
                ["snippet"] = snippet, ["sourceRefs"] = entry["sourceRefs"]?.DeepClone(),
                ["generation"] = state.Generation,
                ["uri"] = SessionContextResourceUri.PartUri(state.RepositoryId, state.ContextId, id, Number(entry, "version"), int.Parse(doc.Get("part"), CultureInfo.InvariantCulture), state.Generation)
            };
            SessionContextState.CopyConditions(entry, hit);
            if (scored.Reason is not null) hit["matchReason"] = scored.Reason;
            hits.Add(hit);
            if (!Fits(result, SessionContextLimits.ReplyTokens, tokens)) { hits.RemoveAt(hits.Count - 1); result["truncated"] = true; break; }
            if (hits.Count >= limit) break;
        }
        if (hits.Count > 0) SuggestReviews(state, result, hits);
        return result;
    }

    // Compare only the current generation of this collection. Hints never replace or merge a saved entry.
    private void SuggestReviews(SessionContextState state, JsonObject result, JsonArray hits)
    {
        var suggestions = new JsonArray();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in hits.OfType<JsonObject>())
        {
            var id = Text(hit, "entryId");
            visited.Add(id);
            if (!fingerprints.TryGetValue(id, out var left) || left.Length < 2) continue;
            float[]? Cached(JsonObject value) =>
                embeddings is { Enabled: true } ? embeddings.Cached(SearchAssist.Sample(Text(value, "title"), Text(value, "text"))) : null;
            var vector = state.Entries[id] is JsonObject entry ? Cached(entry) : null;
            foreach (var (otherId, right) in fingerprints)
            {
                if (visited.Contains(otherId) || state.Entries[otherId] is not JsonObject other || right.Length < 2) continue;
                var overlap = CoCern.Contracts.TextSimilarity.Overlap(left, right);
                var decisions = Text(hit, "kind") == "decision" && Text(other, "kind") == "decision";
                var opposition = decisions ? Opposite(left, right) : null;
                var semantic = vector is null ? 0 : CoCern.Contracts.TextSimilarity.Cosine(vector, Cached(other));
                var conflict = opposition is not null && (overlap >= .4 || semantic >= .7);
                if (!conflict && (opposition is not null || overlap < .8 && semantic < .92)) continue;
                var reason = $"Word overlap {overlap:P0}" + (semantic > 0 ? $", semantic {semantic:P0}" : "");
                suggestions.Add(new JsonObject
                {
                    ["kind"] = conflict ? "review_decisions" : "consolidate",
                    ["entryId"] = id, ["version"] = Number(hit, "version"),
                    ["otherEntryId"] = otherId, ["otherVersion"] = Number(other, "version"),
                    ["generation"] = state.Generation,
                    ["reason"] = conflict ? reason + $". Check opposing language ({opposition})." : reason + ". Review for repeated information."
                });
                if (suggestions.Count == 1) result["suggestions"] = suggestions;
                if (!Fits(result, SessionContextLimits.ReplyTokens - 250, tokens))
                {
                    suggestions.RemoveAt(suggestions.Count - 1);
                    if (suggestions.Count == 0) result.Remove("suggestions");
                    return;
                }
                if (suggestions.Count == 3) return;
            }
        }
    }

    private static string? Opposite(string[] left, string[] right)
    {
        foreach (var (first, second) in OpposingTerms)
            if (left.Contains(first) && right.Contains(second) || left.Contains(second) && right.Contains(first))
                return first + " / " + second;
        foreach (var term in new[] { "not", "never", "without" })
            if (left.Contains(term) != right.Contains(term)) return $"one includes '{term}'";
        return null;
    }

    private static readonly (string, string)[] OpposingTerms =
        [("enable", "disable"), ("enabled", "disabled"), ("allow", "deny"), ("allow", "forbid"),
         ("allowed", "forbidden"), ("require", "optional"), ("always", "never"), ("accept", "reject")];

    public static IEnumerable<string> Parts(string text, ITokenCounter tokens)
    {
        while (text.Length > 0)
        {
            var part = Prefix(text, SessionContextLimits.PartTokens, tokens);
            // Escaped JSON and control-heavy text must also fit the final transport, not just the raw text budget.
            while (part.Length > 0 && (Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(part)) > 3072
                || tokens.Count(System.Text.Json.JsonSerializer.Serialize(part)) > 800))
            {
                var length = part.Length / 2;
                if (length > 0 && char.IsHighSurrogate(part[length - 1]) && char.IsLowSurrogate(part[length])) length--;
                part = part[..length];
            }
            if (part.Length == 0) throw new InvalidOperationException("Cannot form a context part.");
            yield return part;
            text = text[part.Length..];
        }
    }

    public static string Prefix(string text, int budget, ITokenCounter tokens)
    {
        var length = Math.Clamp(tokens.PrefixLength(text, budget), 0, text.Length);
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length])) length--;
        return text[..length];
    }

    public static bool Fits(JsonObject data, int budget, ITokenCounter tokens)
    {
        var json = data.ToJsonString();
        return Encoding.UTF8.GetByteCount(json) <= SessionContextLimits.ReplyBytes && tokens.Count(json) <= budget;
    }

    public static bool FitsResource(JsonObject data, ITokenCounter tokens)
    {
        var text = SessionContextResourceReply.Markdown(data.ToJsonString());
        return Encoding.UTF8.GetByteCount(text) <= SessionContextLimits.ReplyBytes && tokens.Count(text) <= SessionContextLimits.ReplyTokens;
    }

    public void Dispose() { writer.Dispose(); analyzer.Dispose(); directory.Dispose(); }
}
