"""Operator verification and activation through Monolith's standard registration flow."""
import argparse
import json
import sys
from pathlib import Path

import official_models

MODEL = "openai/whisper-small"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("verify", "approve", "revoke"))
    parser.add_argument("--config-root", required=True, type=Path)
    parser.add_argument("--snapshot", type=Path)
    args = parser.parse_args()
    command = [args.action, MODEL, "--config-root", str(args.config_root)]
    if args.snapshot is not None:
        command += ["--snapshot", str(args.snapshot)]

    def gate(profile, receipt, payload, view, approving):
        if not approving or receipt["vramMiB"] != 0:
            raise ValueError("whisper.cpp CPU registration requires a zero VRAM budget")
        # The common registrar has checked the complete immutable upstream file.
        # The managed backend rechecks the same digest on its open native loader handle.
        with (view / "ggml-small.bin").open("rb") as weights:
            magic = weights.read(4).hex()
        return {"format":"ggml","magic":magic,"sha256":profile["files"]["ggml-small.bin"]["sha256"]}

    return official_models.main(command, catalog_path=Path(__file__).with_name("whisper_catalog.json"),
                                runner=gate, gate_check=lambda result: result["magic"] == "6c6d6767")


if __name__ == "__main__":
    try:
        print(json.dumps(main()))
    except (OSError, ValueError) as error:
        sys.exit(str(error))
