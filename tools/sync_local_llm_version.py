"""Synchronize the independent Kernel and Provider builds with the public provider manifest."""
import argparse
import json
from pathlib import Path
import re
import sys

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--core", required=True, type=Path, help="AIKernel.Core source root")
    parser.add_argument("--write", action="store_true", help="update the derived release files")
    args = parser.parse_args()
    providers = Path(__file__).resolve().parents[1]
    provider = providers / "src/Llm/LocalLlmProvider"
    kernel = args.core / "src/AIKernel.Kernel"
    version = json.loads((provider / "local-llm.provider.json").read_bytes())["version"]
    pattern = r"\d+\.\d+\.\d+(?:\.\d+)?"
    if not re.fullmatch(pattern, version):
        parser.error("The manifest must contain a numeric release version.")
    changes = []
    for root, project, package in [(args.core, kernel, "AIKernel.Kernel"), (providers, provider, "AIKernel.Providers.LocalLlm")]:
        changes.append((root / "build/LocalLlm.version", version + "\n"))
        for name in ("README.md", "README-ja.md", "RELEASE_NOTES.md"):
            path = project / "docs" / name
            source = path.read_text(encoding="utf-8")
            if name == "RELEASE_NOTES.md":
                # Historical version references in the change description are intentional.
                expr = rf"(?m)^(# Local model packages |)(?:{pattern})(?=$| pairs | では)"
            else:
                expr = rf"(?m)^(dotnet add package {re.escape(package)} --version ){pattern}$"
            updated, count = re.subn(expr, lambda m: m[1] + version, source)
            if count != (3 if name == "RELEASE_NOTES.md" else 1):
                parser.error(f"Missing or duplicated version fields: {path}")
            changes.append((path, updated))
    for path, expected in changes:
        if not path.exists() or path.read_text(encoding="utf-8") != expected:
            if not args.write:
                parser.error(f"Version differs from {version}: {path}")
            path.write_text(expected, encoding="utf-8", newline="\n")
    print(f"Kernel and LocalLlm release metadata matches manifest {version}.")
    return 0

if __name__ == "__main__":
    sys.exit(main())
