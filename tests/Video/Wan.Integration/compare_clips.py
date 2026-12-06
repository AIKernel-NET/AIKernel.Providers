"""Compare captured decoded frames and check replay for a single validation fixture."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import subprocess

import imageio_ffmpeg
import numpy as np
from PIL import Image


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def decode(path, width, height, count):
    data = subprocess.check_output([imageio_ffmpeg.get_ffmpeg_exe(), "-v", "error", "-i", str(path),
        "-f", "rawvideo", "-pix_fmt", "rgb24", "-threads", "1", "pipe:1"])
    return np.frombuffer(data, dtype=np.uint8).reshape(count, height, width, 3)


def difference(a, b):
    error = a.astype(np.float64) - b.astype(np.float64)
    mse = np.mean(error ** 2)
    return dict(meanAbsolute=float(np.abs(error).mean()), maxAbsolute=int(np.abs(error).max()),
                psnrDb=float(10 * math.log10(255 ** 2 / mse)) if mse else None,
                identicalSamples=float((error == 0).mean()),
                perFrameMeanAbsolute=np.abs(error).mean(axis=(1, 2, 3)).tolist())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("results", type=Path)
    parser.add_argument("evaluation", type=Path)
    args = parser.parse_args()
    by_mode = {"text": [], "image": []}
    for record in sorted(args.results.glob("*/provenance.json")):
        info = json.loads(record.read_text())
        params, model = info["parameters"], info["model"]
        clip = record.with_name("clip.mp4")
        if sha256(clip) != model["sha256"] or model["devicePageIns"] <= 0:
            raise ValueError("Invalid committed output or missing device paging")
        mode = "image" if params["startFrameSha256"] else "text"
        by_mode[mode].append((clip, model, params))
    report = {}
    for mode, runs in by_mode.items():
        if not runs:
            raise ValueError("Missing committed " + mode + " sample")
        clip, model, params = runs[0]
        reference = np.load(args.evaluation / (mode + "-reference.npy"), allow_pickle=False)
        w, h, n = params["Width"], params["Height"], params["Frames"]
        if reference.shape != (n, h, w, 3):
            raise ValueError("Reference dimensions differ from the request")
        metadata_stream = imageio_ffmpeg.read_frames(str(clip))
        try:
            meta = next(metadata_stream)
        finally:
            metadata_stream.close()
        if meta["size"] != (w, h) or meta["fps"] != params["FramesPerSecond"] or meta["codec"] != "h264":
            raise ValueError("Container metadata differs from the request")
        ref_mp4 = args.evaluation / (mode + "-reference.mp4")
        subprocess.run([imageio_ffmpeg.get_ffmpeg_exe(), "-v", "error", "-nostdin", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{w}x{h}", "-r", str(params["FramesPerSecond"]),
            "-i", "pipe:0", "-an", "-c:v", "libx264", "-threads", "1", "-pix_fmt", "yuv420p",
            "-movflags", "+faststart", str(ref_mp4)], input=reference.tobytes(), check=True)
        hashes = [m["rawSha256"] for _, m, _ in runs]
        if any(settings != params for _, _, settings in runs):
            raise ValueError("Repeat runs have different conditioning")
        direct = sorted(args.evaluation.glob(mode + "-[0-9].npy"))
        raw_comparison = None
        for path in direct:
            raw = np.load(path, allow_pickle=False)
            hashes.append(hashlib.sha256(raw.tobytes()).hexdigest())
            if hashes[-1] == model["rawSha256"]:
                raw_comparison = difference(raw, reference)
        delivered = decode(clip, w, h, n)
        report[mode] = dict(runsCompared=len(hashes), rawReplay=len(hashes) >= 2 and len(set(hashes)) == 1,
            rawSha256=hashes, encodedReplay=len(runs) >= 2 and len({m["sha256"] for _,m,_ in runs})==1,
            independentRaw=raw_comparison,
            independentDecodedH264=difference(delivered,decode(ref_mp4,w,h,n)),
            media=dict(width=w,height=h,frames=n,fps=meta["fps"],codec=meta["codec"]),
            seconds=[m["seconds"] for _,m,_ in runs], peakCudaAllocatedBytes=model["peakCudaAllocatedBytes"],
            device=model["device"], pageIns=model["devicePageIns"], backingReads=model["backingReads"])
        if mode == "image":
            start_path = args.evaluation / "start.png"
            if sha256(start_path) != params["startFrameSha256"]:
                raise ValueError("Start image digest differs from the committed receipt")
            with Image.open(start_path) as start:
                input_rgb = np.asarray(start.convert("RGB"))
            report[mode]["firstFrameVsInputMae"] = float(np.abs(delivered[0].astype(float) - input_rgb).mean())
            report[mode]["referenceFirstFrameVsInputMae"] = float(np.abs(reference[0].astype(float) - input_rgb).mean())
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
