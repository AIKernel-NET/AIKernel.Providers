"""Score-conditioned shallow diffusion over separately executable encoder and denoiser networks."""

import json
from pathlib import Path
import numpy as np
import onnxruntime as ort


def runtime(seed):
    ort.set_seed(seed)
    return {"onnxruntime": ort.__version__, "backend": "CPUExecutionProvider"}


def session(model):
    options = ort.SessionOptions()
    options.intra_op_num_threads = 2
    options.inter_op_num_threads = 1
    return ort.InferenceSession(str(model), options, providers=["CPUExecutionProvider"])


def render(notes, bank, seed):
    root = Path(bank)
    cfg = json.loads((root / "provider.json").read_text("utf8"))
    rate, hop = cfg["sample_rate"], cfg["hop"]
    frames = round(notes[-1].end * rate / hop)
    durations = []
    tokens = []
    f0 = np.zeros((1, frames), dtype=np.float32)
    previous = None
    for n in notes:
        a, b = round(n.start * rate / hop), round(n.end * rate / hop)
        if n.midi is None:
            phones = ["SP"]
            previous = None
        else:
            phones = [previous] if n.mora == "ー" and previous else cfg["dictionary"].get(n.mora)
            if not phones:
                raise ValueError("No pronunciation for " + n.mora)
            previous = phones[-1]
            f0[0, a:b] = 440 * 2 ** ((n.midi - 69) / 12)
        if b - a < len(phones):
            raise ValueError("Note is too short for its phonemes")
        # Preserve the score boundaries. Reserve at most 60 ms for the Japanese onset.
        onset = min(max(1, round(0.06 * rate / hop)), max(1, (b - a) // (len(phones) + 1)))
        for j, ph in enumerate(phones):
            durations.append(onset if j < len(phones) - 1 else b - a - onset * (len(phones) - 1))
            tokens.append(cfg["symbols"][ph])
    cond = session(root / "condition.onnx")
    net = session(root / "denoise.onnx")
    vocoder = session(root / "vocoder.onnx")
    wave = synthesize(cfg, cond, net, vocoder, tokens, durations, f0, np.random.default_rng(seed))
    expected = round(notes[-1].end * rate)
    if abs(len(wave) - expected) > hop or not np.isfinite(wave).all():
        raise ValueError("Invalid SVS waveform")
    return np.pad(wave[:expected], (0, max(0, expected - len(wave)))), rate


def synthesize(cfg, cond, net, vocoder, tokens, durations, f0, rng):
    outputs = cond.run(
        None,
        {
            "tokens": np.array([tokens], np.int64),
            "durations": np.array([durations], np.int64),
            "f0": f0,
        },
    )
    aux, *features = outputs
    cache = {v.name: a for v, a in zip(cond.get_outputs()[1:], features)}
    alpha = np.asarray(cfg["alphas"], np.float32)
    steps = cfg["steps"]
    schedule = list(range(0, cfg["depth"], steps))[::-1]
    x0 = (aux - cfg["mel_bias"]) / cfg["mel_scale"]
    x0 = x0.transpose(0, 2, 1)[:, None].astype(np.float32)
    level = alpha[schedule[0]]
    x = np.sqrt(level) * x0 + np.sqrt(1 - level) * rng.standard_normal(
        x0.shape, dtype=np.float32
    )
    for j, t in enumerate(schedule):
        epsilon = net.run(None, {**cache, cfg["state"]: x, cfg["time"]: np.array([t], np.int64)})[0]
        clean = (x - np.sqrt(1 - alpha[t]) * epsilon) / np.sqrt(alpha[t])
        next_alpha = alpha[schedule[j + 1]] if j + 1 < len(schedule) else np.float32(1.0)
        x = np.sqrt(next_alpha) * clean + np.sqrt(1 - next_alpha) * epsilon
    mel = x[:, 0].transpose(0, 2, 1) * cfg["mel_scale"] + cfg["mel_bias"]
    return vocoder.run(None, {"mel": mel.astype(np.float32), "f0": f0})[0].reshape(-1)
