"""Restore the release's managed assemblies from NuGet before building from Git."""
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path
import tempfile
from urllib.request import urlopen
from zipfile import ZipFile


def restore_managed():
    root = Path(__file__).resolve().parent
    inputs = json.loads((root / "managed-artifacts.json").read_bytes())
    target = root / "src" / inputs["module"] / "native"
    target.mkdir(parents=True, exist_ok=True)
    for entry in inputs["assemblies"]:
        dest = target / Path(entry["member"]).name
        expected = entry["sha256"]
        if dest.exists() and sha256(dest.read_bytes()).hexdigest() == expected:
            continue
        package = entry["package"].lower()
        version = entry["version"]
        url = f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{package}.{version}.nupkg"
        with urlopen(url, timeout=90) as response:
            archive = response.read()
        if sha256(archive).hexdigest() != entry["packageSha256"]:
            raise ValueError(f"NuGet archive hash mismatch for {package} {version}")
        with ZipFile(BytesIO(archive)) as bundle:
            data = bundle.read(entry["member"])
        if sha256(data).hexdigest() != expected:
            raise ValueError(f"Assembly hash mismatch for {dest.name}")
        with tempfile.NamedTemporaryFile(dir=target, delete=False) as stream:
            temp_path = Path(stream.name)
            try:
                stream.write(data)
            except BaseException:
                stream.close()
                temp_path.unlink(missing_ok=True)
                raise
        try:
            temp_path.replace(dest)
        finally:
            temp_path.unlink(missing_ok=True)


if __name__ == "__main__":
    restore_managed()
