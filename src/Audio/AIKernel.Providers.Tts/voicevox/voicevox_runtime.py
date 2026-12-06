"""Local operator entry point. Point PYTHONPATH to the installed Monolith StandardModels directory."""
import argparse
import hashlib
import io
import json
import sys
import wave
from pathlib import Path

import official_models
from voicevox_http import MODEL, REVISION, STYLE, VOICE, serve, validate_audio
from voicevox_native import VoicevoxCore


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["verify", "approve", "serve", "revoke"])
    parser.add_argument("--config-root", required=True, type=Path)
    parser.add_argument("--snapshot", type=Path)
    parser.add_argument("--core", type=Path)
    parser.add_argument("--onnxruntime", type=Path)
    parser.add_argument("--dictionary", type=Path)
    parser.add_argument("--user-dictionary", type=Path)
    parser.add_argument("--threads", type=int, default=2)
    parser.add_argument("--port", type=int, default=50121)
    args = parser.parse_args()
    command = {"serve":"infer"}.get(args.action, args.action)
    argv = [command, MODEL, "--config-root", str(args.config_root)]
    if args.snapshot is not None:
        argv += ["--snapshot", str(args.snapshot)]
    active = args.config_root / "standard-models" / (MODEL.replace("/", "--") + ".active.json")

    def run(profile, receipt, payload, view, gate):
        if not all((args.core, args.onnxruntime, args.dictionary)):
            raise ValueError("--core, --onnxruntime and --dictionary are required")
        if not 1 <= args.port <= 65535 or receipt.get("vramMiB") != 0:
            raise ValueError("invalid local CPU placement")
        dictionary_copy, revision = None, None
        if args.user_dictionary:
            with args.user_dictionary.open("rb") as source:
                contents = source.read(8 * 1024 * 1024 + 1)
            if len(contents) > 8 * 1024 * 1024:
                raise ValueError("User dictionary exceeds 8 MiB")
            dictionary_copy = view / "user-dictionary.json"
            dictionary_copy.write_bytes(contents)
            revision = hashlib.sha256(contents).hexdigest()
        with VoicevoxCore(args.core, args.onnxruntime, args.dictionary, view / "0.vvm",
                          args.threads, dictionary_copy) as engine:
            if gate:
                if not any(s["name"] == VOICE and any(t["id"] == STYLE and t["name"]=="ノーマル" for t in s["styles"]) for s in engine.speakers):
                    raise ValueError("registered voice not found")
                query = engine.analyze("create_audio_query", "音声の確認です。", STYLE)
                validate_audio(query)
                wav = engine.render(query, STYLE, True)
                with wave.open(io.BytesIO(wav)) as w:
                    pcm = w.readframes(w.getnframes())
                    return {"style":STYLE,"core":engine.version,"modelRevision":REVISION,"sampleRate":w.getframerate(),
                            "frames":w.getnframes(),"audible":any(pcm),"dictionaryRevision":revision}
            original = receipt.copy()
            def is_active():
                try:
                    return json.loads(active.read_bytes()) == original
                except (OSError, ValueError):
                    return False
            return serve(engine, args.port, is_active, revision)

    return official_models.main(argv, catalog_path=Path(__file__).with_name("voicevox_catalog.json"),
                                runner=run, request_reader=dict,
                                gate_check=lambda result: result["audible"] and result["frames"] > 0
                                and result["sampleRate"] == 24000 and result["style"] == STYLE)


if __name__ == "__main__":
    try:
        print(json.dumps(main(), ensure_ascii=True))
    except (ValueError, OSError, RuntimeError) as exc:
        sys.exit(f"{type(exc).__name__}: {exc}")
