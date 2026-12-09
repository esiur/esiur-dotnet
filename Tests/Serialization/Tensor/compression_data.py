"""Data for the compression case of the tensor benchmark (docs/tensor-compression.md).

    python compression_data.py <output folder> <text folder>...

Trains a small next-word model with NumPy on the text given (word embedding, one ReLU layer, a
softmax over hashed words), deterministically for one corpus, and writes 4 MiB tensors of what it
holds and computes: weights, ReLU activations, gradients, and the attention masks of a batch of the
corpus' paragraphs. Nothing is downloaded. Each file is raw little-endian elements, and its name is
<case>.<element size>.bin.
"""
import pathlib
import re
import sys

import numpy as np

VOCABULARY, EMBEDDING, CONTEXT, HIDDEN, CLASSES = 8192, 128, 8, 4096, 1024
BATCH, STEPS, RATE = 256, 1500, 1e-3


def corpus(folders):
    paragraphs = []
    for folder in folders:
        for path in sorted(pathlib.Path(folder).rglob("*")):
            if path.suffix in {".md", ".cs", ".ts", ".py", ".go"} and "node_modules" not in path.parts:
                text = path.read_text(encoding="utf-8", errors="ignore")
                paragraphs += [p for p in re.split(r"\n\s*\n", text) if p.strip()]
    return [re.findall(r"\w+|[^\w\s]", p) for p in paragraphs]


def main():
    out = pathlib.Path(sys.argv[1])
    out.mkdir(parents=True, exist_ok=True)
    paragraphs = corpus(sys.argv[2:])
    words = [w for p in paragraphs for w in p]
    values, counts = np.unique(np.array(words), return_counts=True)
    rank = {w: i for i, w in enumerate(values[np.lexsort((values, -counts))])}
    ids = np.array([min(rank[w], VOCABULARY - 1) for w in words])
    rng = np.random.default_rng(20261209)

    def normal(rows, columns, scale):
        return (rng.standard_normal((rows, columns)) * scale).astype(np.float32)

    weights = {
        "embedding": normal(VOCABULARY, EMBEDDING, 0.1),
        "hidden": normal(EMBEDDING * CONTEXT, HIDDEN, (2 / (EMBEDDING * CONTEXT)) ** 0.5),
        "bias": np.zeros((1, HIDDEN), np.float32),
        "output": normal(HIDDEN, CLASSES, 0.01),
    }
    first = {k: np.zeros_like(v) for k, v in weights.items()}
    second = {k: np.zeros_like(v) for k, v in weights.items()}

    def step(batch):
        x, y = batch
        inputs = weights["embedding"][x].reshape(len(x), -1)
        hidden = np.maximum(inputs @ weights["hidden"] + weights["bias"], 0)
        logits = hidden @ weights["output"]
        p = np.exp(logits - logits.max(1, keepdims=True))
        p /= p.sum(1, keepdims=True)
        loss = -np.log(p[np.arange(len(y)), y] + 1e-9).mean()
        p[np.arange(len(y)), y] -= 1
        p /= len(y)
        back = (p @ weights["output"].T) * (hidden > 0)
        embedding = np.zeros_like(weights["embedding"])
        np.add.at(embedding, x, (back @ weights["hidden"].T).reshape(*x.shape, EMBEDDING))
        return loss, hidden, {
            "embedding": embedding, "hidden": inputs.T @ back,
            "bias": back.sum(0, keepdims=True), "output": hidden.T @ p,
        }

    def sample():
        at = rng.integers(0, len(ids) - CONTEXT - 1, BATCH)
        return ids[at[:, None] + np.arange(CONTEXT)], ids[at + CONTEXT] % CLASSES

    print(f"{len(words):,} words, {len(paragraphs):,} paragraphs")
    for t in range(1, STEPS + 1):
        loss, _, gradients = step(sample())
        for k, g in gradients.items():
            first[k] = 0.9 * first[k] + 0.1 * g
            second[k] = 0.999 * second[k] + 0.001 * g * g
            weights[k] -= RATE * (first[k] / (1 - 0.9**t)) / (np.sqrt(second[k] / (1 - 0.999**t)) + 1e-8)
        if t % 250 == 0:
            print(f"step {t}: loss {loss:.3f}", flush=True)

    _, hidden, gradients = step(sample())

    def write(name, array):
        data = array.tobytes()[: 4 << 20]
        (out / f"{name}.{array.itemsize}.bin").write_bytes(data)
        nonzero = np.count_nonzero(np.frombuffer(data, array.dtype)) * array.itemsize / len(data)
        print(f"{name}: {array.dtype}, {len(data):,} bytes, {nonzero:.1%} nonzero")

    def bfloat16(array):
        return (array.view(np.uint32) >> 16).astype(np.uint16)

    layer = weights["hidden"]
    write("weights-f32", layer)
    write("weights-bf16", bfloat16(layer))
    write("weights-int8", np.rint(layer / np.abs(layer).max(1, keepdims=True) * 127).astype(np.int8))
    write("relu-f32", hidden)
    write("relu-bf16", np.concatenate([bfloat16(hidden), bfloat16(step(sample())[1])]))
    write("gradient-dense-f32", gradients["hidden"])
    write("gradient-embedding-f32", gradients["embedding"])

    # [16, 1, 512, 512]: a causal mask that also hides the padding of each sequence.
    chosen = rng.choice([len(p) for p in paragraphs if len(p) > 4], 16)
    causal = np.tril(np.ones((512, 512), bool))
    mask = np.stack([causal & (np.arange(512) < min(n, 512)) for n in chosen])
    write("mask-bool", mask.astype(np.uint8))
    write("mask-f32", np.where(mask, np.float32(0), np.float32(-np.inf)))


main()
