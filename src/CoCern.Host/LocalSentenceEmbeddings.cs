using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CoCern.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace CoCern.Host;

/// <summary>One local MiniLM encoder per hub. Contending callers can still use lexical search.</summary>
public sealed class LocalSentenceEmbeddings : ISentenceEmbeddings, IDisposable
{
    private const int MaxCharacters = 2048;
    private const int MaxTokens = 256;
    private const int Dimensions = 384;
    private const int MaxVectors = 4096;
    private readonly ConcurrentDictionary<string, float[]> vectors = new(StringComparer.Ordinal);
    private readonly Queue<string> insertionOrder = new();
    private readonly Lock inference = new();
    private readonly BertTokenizer? tokenizer;
    private readonly ILogger<LocalSentenceEmbeddings> logger;
    private volatile InferenceSession? session;

    public LocalSentenceEmbeddings(IConfiguration configuration, ILogger<LocalSentenceEmbeddings> logger)
    {
        this.logger = logger;
        var settings = configuration.GetSection("Relay:Embeddings");
        if (!bool.TryParse(settings["Enabled"], out var enabled) || !enabled) return;
        try
        {
            var directory = settings["ModelDirectory"];
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
                directory.StartsWith(@"\\", StringComparison.Ordinal) || directory.StartsWith("//", StringComparison.Ordinal))
                throw new InvalidDataException();
            var model = Path.Combine(directory, "model.onnx");
            var vocab = Path.Combine(directory, "vocab.txt");
            if (!File.Exists(model) || !File.Exists(vocab)) throw new FileNotFoundException();

            tokenizer = BertTokenizer.Create(vocab, new BertOptions
            {
                LowerCaseBeforeTokenization = true, ApplyBasicTokenization = true, RemoveNonSpacingMarks = true
            });
            OrtEnv.Instance().DisableTelemetryEvents();
            using var options = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            session = new InferenceSession(model, options);
            // Check the local export, vocabulary and output shape before accepting any search requests.
            if (Encode(session, tokenizer, "local search") is null) throw new InvalidDataException();
            logger.LogInformation("Local MiniLM sentence embeddings are enabled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Dispose();
            logger.LogWarning("Local sentence embeddings unavailable ({ErrorType}). Using lexical search.", ex.GetType().Name);
        }
    }

    public bool Enabled => session is not null;

    private static ReadOnlySpan<char> Prefix(string text)
    {
        var length = Math.Min(text.Length, MaxCharacters);
        if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
        return text.AsSpan(0, length);
    }

    // Only hashes and normalized vectors are retained. Restarting with another model starts a new cache.
    private static string Fingerprint(ReadOnlySpan<char> text)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(text), hash);
        return Convert.ToHexString(hash);
    }

    public float[]? Cached(string text) =>
        Enabled && vectors.TryGetValue(Fingerprint(Prefix(text)), out var vector) ? vector : null;

    public float[]? Embed(string text)
    {
        if (!Enabled) return null;
        var input = Prefix(text);
        if (input.IsWhiteSpace()) return null;
        var key = Fingerprint(input);
        if (vectors.TryGetValue(key, out var hit)) return hit;
        if (!inference.TryEnter()) return null;
        try
        {
            if (session is not { } encoder || tokenizer is null) return null;
            if (vectors.TryGetValue(key, out hit)) return hit;
            var vector = Encode(encoder, tokenizer, input);
            if (vector is null) return null;
            if (insertionOrder.Count >= MaxVectors) vectors.TryRemove(insertionOrder.Dequeue(), out _);
            insertionOrder.Enqueue(key);
            vectors[key] = vector;
            return vector;
        }
        catch (ArgumentException) { return null; }
        catch (OnnxRuntimeException)
        {
            Dispose();
            logger.LogWarning("Local embedding inference failed. Using lexical search until the next hub restart.");
            return null;
        }
        finally { inference.Exit(); }
    }

    private static float[]? Encode(InferenceSession encoder, BertTokenizer tokenizer, ReadOnlySpan<char> input)
    {
        var pieces = tokenizer.EncodeToIds(input, MaxTokens - 2, false, out _, out _);
        if (pieces.Count == 0) return null;
        var ids = new long[pieces.Count + 2];
        ids[0] = tokenizer.ClassificationTokenId;
        for (var i = 0; i < pieces.Count; i++) ids[i + 1] = pieces[i];
        ids[^1] = tokenizer.SeparatorTokenId;
        long[] shape = [1, ids.Length];
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        using var tokenIds = OrtValue.CreateTensorValueFromMemory(ids, shape);
        using var attention = OrtValue.CreateTensorValueFromMemory(mask, shape);
        using var types = encoder.InputMetadata.ContainsKey("token_type_ids")
            ? OrtValue.CreateTensorValueFromMemory(new long[ids.Length], shape) : null;
        var inputs = new Dictionary<string, OrtValue> { ["input_ids"] = tokenIds, ["attention_mask"] = attention };
        if (types is not null) inputs["token_type_ids"] = types;
        using var run = new RunOptions();
        using var outputs = encoder.Run(run, inputs, ["last_hidden_state"]);
        var hidden = outputs[0].GetTensorDataAsSpan<float>();
        if (hidden.Length != ids.Length * Dimensions) return null;
        // No padding. L2 normalization cancels the sequence-length divisor of mean pooling.
        var vector = new float[Dimensions];
        for (var offset = 0; offset < hidden.Length; offset += Dimensions)
            for (var i = 0; i < Dimensions; i++) vector[i] += hidden[offset + i];
        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        if (!float.IsFinite(norm) || norm == 0) return null;
        for (var i = 0; i < Dimensions; i++) vector[i] /= norm;
        return vector;
    }

    public void Dispose()
    {
        lock (inference)
        {
            var encoder = session;
            session = null;
            vectors.Clear();
            insertionOrder.Clear();
            encoder?.Dispose();
        }
    }
}
