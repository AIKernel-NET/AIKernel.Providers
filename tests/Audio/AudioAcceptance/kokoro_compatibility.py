"""Exercise both local HTTP generations. Arguments: old nupkg, old client DLL, candidate client DLL, new adapter, model directory, dotnet, output directory."""
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from zipfile import ZipFile

old_package, old_client, client, new_adapter, models, dotnet, output = map(Path, sys.argv[1:])
output.mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory() as scratch:
    old_adapter = Path(scratch) / "kokoro_http.py"
    with ZipFile(old_package) as package:
        old_adapter.write_bytes(package.read("samples/kokoro_http.py"))
    for kind, adapter in [("extended", new_adapter), ("legacy", old_adapter)]:
        # The sample prints the OS-assigned loopback port once the model has loaded.
        process = subprocess.Popen([sys.executable, "-B", str(adapter), "--model", str(models/"kokoro-v1.0.onnx"),
                                    "--voices", str(models/"voices-v1.0.bin"), "--port", "0"],
                                   stdout=subprocess.PIPE, text=True)
        try:
            for line in process.stdout:
                match = re.search(r"Ready on (http://127[.]0[.]0[.]1:\d+/)", line)
                if match:
                    endpoint = match[1]
                    break
            else:
                raise RuntimeError("Kokoro did not start")
            if kind == "extended":
                result = subprocess.check_output([str(dotnet), str(old_client), endpoint, str(output)], timeout=180)
                (output/"old-client-new-runtime.json").write_bytes(result)
            result = subprocess.check_output([str(dotnet), str(client), "tts", endpoint, kind], timeout=180)
            (output/("new-client-"+kind+".txt")).write_bytes(result)
            print(kind, "OK", flush=True)
        finally:
            process.terminate()
            process.wait(timeout=30)
