"""Compare with the operator's verified, local TheoriaCast O4 service. No data or settings are changed."""
import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import URLError
from urllib.request import urlopen
from uuid import uuid4

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("python", "service", "manifest", "cuda-dll-dir", "gpu-uuid", "dotnet", "assembly", "cpu-model", "output"):
        parser.add_argument("--" + key, required=True)
    a = parser.parse_args()
    with socket.socket() as available:
        available.bind(("127.0.0.1", 0))
        port = available.getsockname()[1]
    endpoint = f"http://127.0.0.1:{port}/"
    run_id = "aikernel-e5-" + uuid4().hex
    env = {**os.environ, "PYTHONDONTWRITEBYTECODE": "1"}
    with tempfile.TemporaryFile() as logs:
        command = [a.python, "-B", "-X", "utf8", a.service, "--manifest", a.manifest,
                   "--port", str(port), "--gpu-uuid", a.gpu_uuid, "--cuda-dll-dir", a.cuda_dll_dir,
                   "--threads", "2", "--run-id", run_id]
        service = subprocess.Popen(command, cwd=Path(a.service).parent, env=env, stdout=logs, stderr=logs)
        try:
            for _ in range(90):
                if service.poll() is not None:
                    logs.seek(0)
                    raise RuntimeError(logs.read().decode("utf-8",errors="replace")[-1800:])
                try:
                    with urlopen(endpoint + "info", timeout=1) as response:
                        info = json.load(response)
                    if info.get("run_id") != run_id or info.get("gpu_uuid") != a.gpu_uuid:
                        raise RuntimeError("Unexpected reference service")
                    break
                except (URLError,TimeoutError):
                    time.sleep(0.5)
            else:
                raise TimeoutError("Reference service did not become ready")
            subprocess.run([a.dotnet, a.assembly, a.cpu_model, a.output, endpoint], check=True, timeout=120)
        finally:
            if service.poll() is None:
                if os.name == "nt":
                    # The Windows venv launcher starts a child interpreter that owns the GPU.
                    subprocess.run(["taskkill", "/PID", str(service.pid), "/T", "/F"], stdout=subprocess.DEVNULL, check=True)
                else:
                    service.terminate()
            try:
                service.wait(timeout=5)
            except subprocess.TimeoutExpired:
                service.kill()
                service.wait()
if __name__ == "__main__":
    main()
