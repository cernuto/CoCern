# Local sentence embeddings

CoCern can compare the meaning of short English passages on the hub PC. This option is off by default. Lexical search works without a model. The host includes the ONNX Runtime CPU package and BERT tokenizer. No separate Python installation, GPU or inference service is required.

## Download and verify the files

The hub package and Git checkout omit the model files. Download both files from [all-MiniLM-L6-v2 revision `1110a24`](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/tree/1110a243fdf4706b3f48f1d95db1a4f5529b4d41) to the same folder, for example `C:\CoCernModels\MiniLM`. For an offline hub, transfer the files from a trusted machine.

| File | SHA-256 for this revision |
| --- | --- |
| [model.onnx](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/blob/1110a243fdf4706b3f48f1d95db1a4f5529b4d41/onnx/model.onnx) | `6FD5D72FE4589F189F8EBC006442DBB529BB7CE38F8082112682524616046452` |
| [vocab.txt](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/blob/1110a243fdf4706b3f48f1d95db1a4f5529b4d41/vocab.txt) | `07ECED375CEC144D27C900241F3E339478DEC958F92FDDBC551F295C992038A3` |

Run this in PowerShell on the hub PC and compare both hashes with the table.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath 'C:\CoCernModels\MiniLM\model.onnx', 'C:\CoCernModels\MiniLM\vocab.txt' |
    Format-List Path, Hash
```

If either hash differs, check the revision and download the file again before enabling inference. The model binary is 90,405,214 bytes. A small text file may be a Git LFS pointer.

## Enable on the hub

The hub account needs read access to the folder. Restrict writes to trusted administrators because the runtime loads the model in the hub process.

Add the following settings to the host configuration, merging them into any existing `Relay` object. Alternatively set `Relay__Embeddings__Enabled` and `Relay__Embeddings__ModelDirectory` in the host environment.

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

## Verify the installation

Restart the hub and run a [similar task search](reference.md#search). On first use, the provider checks the vocabulary and runs a local sample through the model. Look for `Local MiniLM sentence embeddings are enabled.` in the hub log. A result with `local semantic match` in its reason confirms that semantic matching contributed to that result. A query can return only lexical matches even when the model is working.

If the hub logs a warning, check the configured path, the hub account’s read access, both hashes and the ONNX Runtime installation. Lexical search remains available. Restart the hub after correcting the installation or changing the model. To disable inference, set `Enabled` to `false` and restart.

## Runtime behavior

The host makes no model downloads or remote inference calls. It tokenizes at most the first 2,048 UTF-16 code units and limits the result to 256 WordPiece tokens including the two special tokens. It pools the unpadded final token states and normalizes the result to a 384-dimensional unit vector. Long passages that differ only beyond the cutoff can therefore match.

The provider runs one inference at a time. A concurrent cache miss can return without a vector so the caller can continue with lexical results. The hub keeps up to 4,096 vectors in memory, keyed by SHA-256 fingerprints of the input prefixes. Older entries are evicted first. The cache stores no source text or search results. Restarting clears it, including after a model or vocabulary change.

Use the original model export with `input_ids`, `attention_mask`, optional `token_type_ids`, and a float `last_hidden_state` output. A different ONNX model with the same vector length may still require a different vocabulary or pooling strategy.
