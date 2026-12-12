namespace CoCern.Core;

/// <summary>Optional local inference. Null means this text has no usable vector. Treat shared results as immutable.</summary>
public interface ISentenceEmbeddings
{
    bool Enabled { get; }
    float[]? Cached(string text) => null;
    float[]? Embed(string text);
}
