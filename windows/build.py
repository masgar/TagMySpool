#!/usr/bin/env python3
"""Crea TagMySpool.exe nella cartella principale (Windows x64, un solo file). Con --resources prepara solo le risorse."""
import importlib.util
import shutil
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

sys.dont_write_bytecode = True  # niente __pycache__ in mac/
HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
RESOURCES = HERE / "Resources"

spec = importlib.util.spec_from_file_location("mac_build", ROOT / "mac/build.py")
mac_build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mac_build)


def make_icon(target):
    sizes = (16, 24, 32, 48, 64, 128, 256)
    with tempfile.TemporaryDirectory(dir=RESOURCES) as work:
        master = Path(work) / "icon.png"
        subprocess.run(["swift", str(ROOT / "mac/icon.swift"), str(master)], check=True)
        images = []
        for size in sizes:
            path = Path(work) / f"{size}.png"
            subprocess.run(["sips", "-z", str(size), str(size), str(master), "--out", str(path)],
                           check=True, capture_output=True)
            images.append(path.read_bytes())
    # Formato ICO: intestazione, indice, poi le immagini PNG
    data = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    for size, image in zip(sizes, images):
        data += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(image), offset)
        offset += len(image)
    target.write_bytes(data + b"".join(images))


def main():
    RESOURCES.mkdir(exist_ok=True)
    shutil.rmtree(RESOURCES / "dumps", ignore_errors=True)
    mac_build.copy_dumps(RESOURCES / "dumps")
    if not (RESOURCES / "AppIcon.ico").exists():
        make_icon(RESOURCES / "AppIcon.ico")
    if "--resources" in sys.argv:
        return

    subprocess.run(["dotnet", "publish", str(HERE / "TagMySpool.csproj"), "-c", "Release", "-r", "win-x64",
                    "--self-contained", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
                    "-p:EnableCompressionInSingleFile=true", "-o", str(HERE / "bin/publish"), "--nologo"], check=True)
    target = HERE.parent / "TagMySpool.exe"
    shutil.copy(HERE / "bin/publish/TagMySpool.exe", target)
    print(f"Creato {target}")


if __name__ == "__main__":
    main()
