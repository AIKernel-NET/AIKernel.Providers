"""Private one-job worker. Its parent validates assets and publishes the finished master."""
import json
from pathlib import Path
import sys
from types import SimpleNamespace

import numpy as np
import soundfile as sf
import svs_diffsinger_expression as renderer


def main():
    job = json.load(sys.stdin)
    bank = Path(job["bank"])
    profile = json.loads((bank / "provider.json").read_text("utf-8"))
    if profile["engine"] != "diffsinger" or profile["provider"] != "ritsu-diffsinger-expression-v1":
        raise ValueError("Unsupported DiffSinger profile")
    notes = [SimpleNamespace(**note) for note in job["notes"]]
    seed = job["seed"]
    renderer.runtime(seed)
    samples, rate = renderer.render(notes, bank, seed)
    if rate != 44100 or samples.ndim != 1 or not samples.size or not np.isfinite(samples).all():
        raise ValueError("Invalid master")
    sf.write(job["output"], samples, rate, format="WAV", subtype="PCM_24")
    Path(job["receipt"]).write_text(json.dumps({
        "engine": profile["engine"], "singer_id": profile["provider"],
        "revision": profile["version"], "seed": seed,
    }), encoding="utf-8")


if __name__ == "__main__":
    main()
