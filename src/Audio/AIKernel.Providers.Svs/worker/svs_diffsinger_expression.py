"""Namine Ritsu 1.0.1 learned phoneme timing and MIDI pitch curves for score singing."""
import json
from pathlib import Path
import numpy as np
import svs_diffsinger as acoustic

SPEEDUP = 20
MAX_CORE = 900
EDGE = 8


def runtime(seed):
    return dict(**acoustic.runtime(seed), duration_model="dur.onnx", pitch_model="pitch.onnx",
                pitch_speedup=SPEEDUP, phrasing_version=1)


def allocate(weights, frames):
    """Fit the duration predictor's relative lengths to this mora's exact score interval."""
    weights = np.asarray(weights, np.float64)
    if len(weights) > frames or not len(weights) or not np.isfinite(weights).all():
        raise ValueError("Note duration or duration prediction is invalid")
    weights = np.maximum(weights, 0)
    if not weights.any():
        weights = np.ones_like(weights)
    exact = (frames - len(weights)) * weights / weights.sum()
    result = np.floor(exact).astype(np.int64) + 1
    order = np.argsort(-(exact - np.floor(exact)), kind="stable")
    result[order[:frames - result.sum()]] += 1
    return result


def score_groups(notes, cfg):
    groups = []
    previous = None
    scale = cfg["sample_rate"] / cfg["hop"]
    for n in notes:
        start, end = round(n.start * scale), round(n.end * scale)
        if n.midi is None:
            phones, previous = ["SP"], None
        else:
            phones = [previous] if n.mora == "ー" and previous else cfg["dictionary"].get(n.mora)
            if not phones:
                raise ValueError("No pronunciation for " + str(n.mora))
            previous = phones[-1]
        if end - start < len(phones):
            raise ValueError("Note is too short for its phonemes")
        # Only subdivide very long holds. Continue their vowel without repeating the initial consonant.
        count = (end-start+MAX_CORE-1)//MAX_CORE
        for i in range(count):
            a = start + (end-start)*i//count
            b = start + (end-start)*(i+1)//count
            groups.append((a,b,n.midi,[cfg["symbols"][p] for p in (phones if i==0 else phones[-1:])]))
    return groups


def predict(groups, linguistic, duration, pitch, pad_token):
    voiced = [i for i,g in enumerate(groups) if g[2] is not None]
    if not voiced:
        raise ValueError("A pitch prediction needs a voiced note")
    # The 1.0.1 graph has no rest-mask input. Its conditioning uses a neighbouring note's pitch.
    tones = [g[2] if g[2] is not None else groups[min(voiced,key=lambda v:abs(v-i))][2] for i,g in enumerate(groups)]
    midi = np.array([[tones[0], *tones, tones[-1]]], np.float32)
    counts = [1, *(len(g[3]) for g in groups), 1]
    lengths = [12, *(g[1]-g[0] for g in groups), 12]
    phones = [pad_token, *(p for g in groups for p in g[3]), pad_token]
    enc, mask = linguistic.run(None, {"tokens":np.array([phones],np.int64),
                                     "word_div":np.array([counts],np.int64), "word_dur":np.array([lengths],np.int64)})
    raw = duration.run(None, {"encoder_out":enc,"x_masks":mask,
                              "ph_midi":np.repeat(midi.astype(np.int64),counts,axis=1)})[0][0]
    phoneme_durations = []
    offset = 0
    for n,frames in zip(counts,lengths):
        phoneme_durations.extend(allocate(raw[offset:offset+n],frames))
        offset += n
    predicted = pitch.run(None, {"encoder_out":enc,"ph_dur":np.array([phoneme_durations],np.int64),
        "note_midi":midi,"note_dur":np.array([lengths],np.int64),"pitch":np.full((1,sum(lengths)),60,np.float32),
        "retake":np.ones((1,sum(lengths)),bool),"speedup":np.array(SPEEDUP,np.int64)})[0]
    if predicted.shape != (1,sum(lengths)) or not np.isfinite(predicted).all():
        raise ValueError("Invalid learned F0 contour")
    predicted = anchor_sustains(predicted[0], midi[0], lengths, [False, *(g[2] is not None for g in groups), False])[None,:]
    sounding = np.repeat([False, *(g[2] is not None for g in groups), False],lengths)
    f0 = np.zeros_like(predicted)
    f0[:,sounding] = 440.0 * np.exp2((predicted[:,sounding] - 69.0) / 12.0)
    return phones, phoneme_durations, f0


def anchor_sustains(curve, midi, lengths, sung):
    """Correct sustained detuning while retaining the predictor's attacks, transitions and vibrato."""
    position = 0
    anchors, offsets = [], []
    for tone, length, voiced in zip(midi,lengths,sung):
        if voiced and length >= 6:
            first, last = position+length//3, position+(length*3)//4
            drift = float(np.median(curve[first:last])) - tone
            correction = drift - np.clip(drift, -.20, .20)
            anchors.extend([first,last-1])
            offsets.extend([correction,correction])
        elif not voiced:
            anchors.append(position+length//2)
            offsets.append(0.)
        position += length
    if not anchors:
        return curve
    return (curve - np.interp(np.arange(len(curve)),anchors,offsets)).astype(np.float32)


def render(notes, bank, seed):
    root = Path(bank)
    cfg = json.loads((root/"provider.json").read_text("utf8"))
    groups = score_groups(notes,cfg)
    starts = np.array([g[0] for g in groups])
    ends = np.array([g[1] for g in groups])
    rate,hop = cfg["sample_rate"],cfg["hop"]
    total = int(ends[-1])
    sessions = [acoustic.session(root/(n+".onnx")) for n in
                ("linguistic","dur","pitch","condition","denoise","vocoder")]
    rng = np.random.default_rng(seed)
    wave = np.zeros(total*hop,np.float32)
    start = 0
    while start < total:
        end = min(start+MAX_CORE,total)
        if end < total:
            boundaries = [g[1] for g in groups if start+MAX_CORE//2 <= g[1] <= end]
            rests = [g[1] for g in groups if g[2] is None and start+MAX_CORE//2 <= g[1] <= end]
            if rests or boundaries:
                end = (rests or boundaries)[-1]
        a,b = max(0,start-EDGE),min(total,end+EDGE)
        # Include neighbouring notes for the predictor and vocoder, even at forced chunk boundaries.
        first = int(np.searchsorted(ends,max(0,a-24),side="right"))
        last = int(np.searchsorted(starts,min(total,b+24),side="left"))
        context = groups[first:last]
        if any(g[2] is not None for g in context):
            tokens,durations,f0 = predict(context,*sessions[:3],cfg["symbols"]["SP"])
            raw = acoustic.synthesize(cfg,*sessions[3:],tokens,durations,f0,rng)
            if len(raw) != f0.shape[1]*hop or not np.isfinite(raw).all():
                raise ValueError("Invalid DiffSinger waveform")
            offset = (12+a-context[0][0])*hop
            chunk = raw[offset:offset+(b-a)*hop].copy()
            if start:
                overlap = min(b-start+EDGE,2*EDGE)*hop
                chunk[:overlap] *= np.arange(overlap,dtype=np.float32)/(2*EDGE*hop)
            if end<total:
                overlap = (b-end+EDGE)*hop
                chunk[-overlap:] *= 1-np.arange(overlap,dtype=np.float32)/(2*EDGE*hop)
            wave[a*hop:b*hop] += chunk
        start = end
    expected = round(notes[-1].end*rate)
    return np.pad(wave[:expected],(0,max(0,expected-len(wave)))), rate
