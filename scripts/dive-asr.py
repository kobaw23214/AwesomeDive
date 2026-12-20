#!/usr/bin/env python3
"""Install Pogo Dive's local speech files into <directory>/v2.0.4.

Run outside the app bundle. Point the web server at the parent directory.
To install offline, pass --archive with the upstream tar.bz2 from
https://github.com/k2-fsa/sherpa-onnx/releases/tag/v2.0.4 .
"""

import argparse
import hashlib
from pathlib import Path
import shutil
import tarfile
import tempfile
import urllib.request

VERSION = "v2.0.4"
BUNDLE = "sherpa-onnx-wasm-2.0.4-vad-asr-sense-voice-int8-silero-vad"
URL = f"https://github.com/k2-fsa/sherpa-onnx/releases/download/{VERSION}/{BUNDLE}.tar.bz2"
ARCHIVE_SHA256 = "839728551f3f3abbe05fba8e8e47e17756648298c9ac5fb59cf0f1e740ebd37b"
STEM = "sherpa-onnx-wasm-main-vad-asr"
FILES = {
    "sherpa-onnx-asr.js": "b95d619a9f857e412c964c1c3184d341f926a6d2afa1879f0bd627dcbd6f62bc",
    STEM + ".js": "05f9786551eadcb5437f483c2e1b23f1de0a34a2522b04024eb10d639608643a",
    STEM + ".wasm": "bcdb4f39353785f1848cd8cf4a5cd6ada6cb017ed6a142b442f34d16fe0b32ad",
    STEM + ".data": "4c063aa4af215b02b6c127f3b7be8ae8405ff1285a18117e746f4abe53e5b3be",
}
NOTICE = Path(__file__).with_name("dive-asr-NOTICE.txt")


def verify(path: Path, expected: str) -> None:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != expected:
        raise SystemExit(f"SHA-256 mismatch for {path}")


def check(directory: Path) -> None:
    for name, checksum in FILES.items():
        verify(directory / name, checksum)
    if (directory / "NOTICE.txt").read_bytes() != NOTICE.read_bytes():
        raise SystemExit(f"Unexpected notice in {directory}")


def install(directory: Path, archive: Path) -> None:
    target = directory / VERSION
    if target.exists():
        check(target)
        print(f"Already installed and verified: {target}")
        return
    directory.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=directory) as tmp:
        if not archive:
            archive = Path(tmp) / "bundle.tar.bz2"
            print(f"Downloading {URL}", flush=True)
            with urllib.request.urlopen(URL, timeout=120) as src, archive.open("wb") as dst:
                shutil.copyfileobj(src, dst)
        verify(archive, ARCHIVE_SHA256)
        stage = Path(tmp) / VERSION
        stage.mkdir()
        with tarfile.open(archive, "r:bz2") as bundle:
            for member in bundle:
                name = Path(member.name).name
                if Path(member.name).parts != (BUNDLE, name) or name not in FILES or not member.isfile():
                    continue
                with bundle.extractfile(member) as src, (stage / name).open("xb") as dst:
                    shutil.copyfileobj(src, dst)
        shutil.copyfile(NOTICE, stage / "NOTICE.txt")
        check(stage)
        stage.rename(target)
    print(f"Installed and verified: {target}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--archive", type=Path)
    args = parser.parse_args()
    install(args.directory, args.archive)
