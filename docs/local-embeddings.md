# Local sentence embeddings

CoCern can compare the meaning of short English passages on the hub PC. This option is off by default. Lexical search works without a model. The host includes the ONNX Runtime CPU package and BERT tokenizer. No separate Python installation, GPU or inference service is required.

## Enable on the hub

1. Choose a trusted revision of [sentence-transformers/all-MiniLM-L6-v2](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2). Obtain [onnx/model.onnx](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/blob/main/onnx/model.onnx) and [vocab.txt](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/blob/main/vocab.txt) from that same revision. Verify that Git LFS resolved the pointer to the actual model binary. For an offline hub, transfer the files from a trusted machine.
2. Put both files directly in one local directory. For example, use `C:\CoCernModels\MiniLM\model.onnx` and `C:\CoCernModels\MiniLM\vocab.txt`. The hub account needs read access. Restrict writes to trusted administrators because the runtime loads the model in the hub process.
3. Add the following settings to the host configuration, merging them into any existing `Relay` object. Alternatively set `Relay__Embeddings__Enabled` and `Relay__Embeddings__ModelDirectory` in the host environment.

```json
{
  "Relay": {
    "Embeddings": {
      "Enabled": true,
      "ModelDirectory": "C:\\CoCernModels\\MiniLM"
    }
  }
}
```

4. Restart the hub. On first use of the provider, the host checks the vocabulary and runs a local sample through the model. Look for `Local MiniLM sentence embeddings are enabled.` in the hub log. An unavailable model, incompatible output or missing runtime produces a warning and leaves lexical search available. Fix the installation and restart to retry. To disable inference, set `Enabled` to `false` and restart.

## Runtime behavior

The host makes no model downloads or remote inference calls. It tokenizes at most the first 2,048 UTF-16 code units and limits the result to 256 WordPiece tokens including the two special tokens. It pools the unpadded final token states and normalizes the result to a 384-dimensional unit vector. Long passages that differ only beyond the cutoff can therefore match.

The provider runs one inference at a time. A concurrent cache miss can return without a vector so the caller can continue with lexical results. The hub keeps up to 4,096 vectors in memory, keyed by SHA-256 fingerprints of the input prefixes. Older entries are evicted first. The cache stores no source text or search results. Restarting clears it, including after a model or vocabulary change.

Use the original model export with `input_ids`, `attention_mask`, optional `token_type_ids`, and a float `last_hidden_state` output. A different ONNX model with the same vector length may still require a different vocabulary or pooling strategy.
