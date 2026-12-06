"""Record device memory reported by NVML for direct children of the acceptance host."""
import argparse
import json
from pathlib import Path
import subprocess
import time

parser = argparse.ArgumentParser()
parser.add_argument("pid", type=int)
parser.add_argument("output", type=Path)
args = parser.parse_args()
host = Path("/proc", str(args.pid))
samples = {}
while host.exists():
    children = set()
    for file in host.glob("task/*/children"):
        try:
            children.update(file.read_text().split())
        except FileNotFoundError:
            continue
    if children:
        query = subprocess.run(["nvidia-smi", "--query-compute-apps=pid,used_memory",
            "--format=csv,noheader,nounits"], capture_output=True, text=True, timeout=15)
        if query.returncode == 0:
            for row in query.stdout.splitlines():
                pid, mib = [v.strip() for v in row.split(",", 1)]
                if pid in children and mib.isdecimal():
                    entry = samples.setdefault(pid, dict(samples=0, peakMiB=0, firstObserved=time.time()))
                    entry["samples"] += 1
                    entry["peakMiB"] = max(entry["peakMiB"], int(mib))
                    args.output.write_text(json.dumps(samples, indent=2))
    time.sleep(5)
