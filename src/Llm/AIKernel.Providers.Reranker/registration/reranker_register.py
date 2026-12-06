"""Verify and activate the pinned MiniLM CPU reranker with the standard registrar."""
import argparse
import json
import math
from pathlib import Path
import sys

import official_models

MODEL = "cross-encoder/mmarco-mMiniLMv2-L12-H384-v1"


def check_ranking(profile, receipt, payload, view, approving):
    if not approving or receipt["vramMiB"] != 0:
        raise ValueError("The MiniLM verification gate requires CPU placement")
    import numpy as np
    import onnxruntime as ort
    from tokenizers import Tokenizer

    tokenizer = Tokenizer.from_file(str(view / "tokenizer.json"))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    session = ort.InferenceSession(str(view / "model.onnx"), sess_options=options, providers=["CPUExecutionProvider"])

    def score(query, candidate):
        encoded = tokenizer.encode(query, candidate)
        inputs = {"input_ids": np.array([encoded.ids], dtype=np.int64),
                  "attention_mask": np.array([encoded.attention_mask], dtype=np.int64)}
        return float(session.run(["logits"], inputs)[0].item())

    examples = [("フランスの首都はどこですか？", "フランスの首都はパリです。", "カレーにはスパイスを使います。"),
                ("What is the capital of France?", "Paris is the capital of France.", "A bicycle has two wheels.")]
    scores = [[score(query, relevant), score(query, unrelated)] for query, relevant, unrelated in examples]
    return {"engine": "onnxruntime-cpu", "matched": all(math.isfinite(a) and math.isfinite(b) and a > b for a, b in scores),
            "weightsSha256": profile["files"]["model.onnx"]["sha256"],
            "tokenizerSha256": profile["files"]["tokenizer.json"]["sha256"]}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("verify", "approve", "revoke"))
    parser.add_argument("--config-root", type=Path, required=True)
    parser.add_argument("--snapshot", type=Path)
    args = parser.parse_args()
    command = [args.action, MODEL, "--config-root", str(args.config_root)]
    if args.snapshot is not None:
        command.extend(["--snapshot", str(args.snapshot)])
    return official_models.main(command, catalog_path=Path(__file__).with_name("reranker_catalog.json"),
                                runner=check_ranking, gate_check=lambda result: result["matched"])


if __name__ == "__main__":
    try:
        print(json.dumps(main()))
    except (ValueError, OSError, ImportError, RuntimeError) as exc:
        sys.exit(str(exc))
