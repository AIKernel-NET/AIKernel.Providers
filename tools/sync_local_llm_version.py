"""Check or update LocalLlm documentation against the module version and its Kernel pin."""
import argparse
from pathlib import Path
import re
import xml.etree.ElementTree as ET


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--core", type=Path, help="optionally verify the Kernel source release used for packaging")
    parser.add_argument("--write", action="store_true", help="update derived Provider documentation")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    provider = root / "src/Llm/LocalLlmProvider"
    version = (root / "build/LocalLlm.version").read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:\.\d+)?", version):
        parser.error("Expected a numeric Provider release version.")
    project = ET.parse(provider / "LocalLlmProvider.csproj")
    pin = project.find(".//PackageReference[@Include='AIKernel.Kernel']").get("Version")
    match = re.fullmatch(r"\[(\d+\.\d+\.\d+)\]", pin)
    if not match:
        parser.error("Expected an exact, independent three-part Kernel release.")
    if args.core:
        actual = (args.core / "build/LocalLlm.version").read_text(encoding="utf-8").strip()
        if actual != match[1]:
            parser.error(f"The Provider requires Kernel {match[1]}; supplied Kernel is {actual}.")
    for filename in ("README.md", "README-ja.md", "RELEASE_NOTES.md"):
        path = provider / "docs" / filename
        text = path.read_text(encoding="utf-8")
        prefix = "# AIKernel.Providers.LocalLlm " if filename == "RELEASE_NOTES.md" else "dotnet add package AIKernel.Providers.LocalLlm --version "
        updated, count = re.subn(r"(?m)^" + re.escape(prefix) + r"\d+(?:\.\d+){2,3}$", prefix + version, text)
        if count != 1:
            parser.error(f"Expected one Provider version in {path}.")
        if updated != text:
            if not args.write:
                parser.error(f"Expected Provider {version} in {path}.")
            path.write_text(updated, encoding="utf-8", newline="\n")
    print(f"LocalLlm {version} requires Kernel {match[1]}.")


if __name__ == "__main__":
    main()
