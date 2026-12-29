#!/usr/bin/env python3
"""Compila TagMySpool.app, includendo un dump valido per ogni materiale e colore della raccolta."""
import hashlib
import hmac
import json
import plistlib
import re
import shutil
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
LIBRARY = ROOT / "library"
APP = ROOT / "TagMySpool.app"
KNOWN_TAGS = ROOT / "mac/known_tags.tsv"
SALT = bytes.fromhex("9a759cf2c4f7caff222cb9769b41bc96")


def derive_keys(uid, kind=b"A"):
    prk = hmac.new(SALT, uid, hashlib.sha256).digest()
    block, output = b"", b""
    for counter in range(1, 4):
        block = hmac.new(prk, block + b"RFID-" + kind + b"\0" + bytes([counter]), hashlib.sha256).digest()
        output += block
    return [output[i * 6:i * 6 + 6] for i in range(16)]


def is_valid(data):
    if len(data) != 1024 or data[0] ^ data[1] ^ data[2] ^ data[3] != data[4]:
        return False
    return all(data[s * 64 + 48:s * 64 + 54] == key for s, key in enumerate(derive_keys(data[:4])))


def with_keys_b(data):
    """Alcuni dump non contengono le chiavi B: si completano, essendo derivabili dall'UID."""
    data = bytearray(data)
    for sector, key in enumerate(derive_keys(bytes(data[:4]), b"B")):
        position = sector * 64 + 58
        if not any(data[position:position + 6]):
            data[position:position + 6] = key
    return bytes(data)


def production_date(data):
    return data[12 * 16:13 * 16]


def make_icon(target):
    with tempfile.TemporaryDirectory(dir=ROOT / ".pio") as work:
        master = Path(work) / "icon.png"
        iconset = Path(work) / "AppIcon.iconset"
        iconset.mkdir()
        subprocess.run(["swift", str(ROOT / "mac/icon.swift"), str(master)], check=True)
        for points in (16, 32, 128, 256, 512):
            for scale in (1, 2):
                name = f"icon_{points}x{points}{'@2x' if scale == 2 else ''}.png"
                pixels = str(points * scale)
                subprocess.run(["sips", "-z", pixels, pixels, str(master), "--out", str(iconset / name)],
                               check=True, capture_output=True)
        subprocess.run(["iconutil", "-c", "icns", str(iconset), "-o", str(target)], check=True)


def copy_localizations(resources):
    """Copia le traduzioni, controllando che abbiano le stesse chiavi e gli stessi segnaposto."""
    tables = {}
    for path in sorted((ROOT / "mac/Localizations").glob("*.lproj/Localizable.strings")):
        output = subprocess.run(["plutil", "-convert", "json", "-o", "-", str(path)],
                                check=True, capture_output=True).stdout
        tables[path.parent.name] = json.loads(output)
        shutil.copytree(path.parent, resources / path.parent.name)
    keys = tables["it.lproj"].keys()
    for language, table in tables.items():
        if table.keys() != keys:
            raise SystemExit(f"{language}: chiavi diverse dall'italiano: {sorted(table.keys() ^ keys)}")
        for key, value in table.items():
            if re.findall(r"%(?:@|lld)", key) != re.findall(r"%(?:@|lld)", value):
                raise SystemExit(f"{language}: segnaposto errati in {key!r}")
    print(f"{len(tables)} lingue")


def update_known_tags(found):
    """Aggiorna l'elenco UID, materiale, colore dei tag riscrivibili dalle app.

    Comprende tutti i dump validi, non solo quelli scelti, e le voci non si tolgono mai: così un tag resta
    riconosciuto anche se in seguito per quel colore si usa un altro dump, o se il suo sparisce dalla raccolta.
    """
    known = {}
    if KNOWN_TAGS.exists():
        for line in KNOWN_TAGS.read_text(encoding="utf-8").splitlines():
            uid, material, color = line.split("\t")
            known[uid] = (material, color)
    before = len(known)
    for (_, material, color), dumps in sorted(found.items()):
        for data in dumps:
            known.setdefault(data[:4].hex().upper(), (material, color))
    KNOWN_TAGS.write_text("".join(f"{uid}\t{m}\t{c}\n" for uid, (m, c) in sorted(known.items())), encoding="utf-8")
    print(f"{len(known)} tag riconosciuti ({len(known) - before} nuovi)")


def copy_dumps(dumps):
    """Copia un dump valido per ogni combinazione, scegliendo il più recente."""
    # library/<categoria>/<materiale>/<colore>/<uid>/*dump*.bin
    colors = {}
    for path in LIBRARY.glob("*/*/*/*/*dump*.bin"):
        if path.is_symlink():
            continue
        data = path.read_bytes()
        if is_valid(data):
            colors.setdefault(path.relative_to(LIBRARY).parts[:3], []).append(data)
    for (category, material, color), found in colors.items():
        target = dumps / category / material
        target.mkdir(parents=True, exist_ok=True)
        (target / f"{color}.bin").write_bytes(with_keys_b(max(found, key=production_date)))
    print(f"{len(colors)} combinazioni di materiale e colore")
    update_known_tags(colors)


def main():
    shutil.rmtree(APP, ignore_errors=True)
    macos = APP / "Contents/MacOS"
    dumps = APP / "Contents/Resources/dumps"
    macos.mkdir(parents=True)
    (APP / "Contents/Resources").mkdir()
    (ROOT / ".pio").mkdir(exist_ok=True)

    make_icon(APP / "Contents/Resources/AppIcon.icns")
    copy_localizations(APP / "Contents/Resources")

    copy_dumps(dumps)
    shutil.copy(KNOWN_TAGS, APP / "Contents/Resources")

    with open(APP / "Contents/Info.plist", "wb") as handle:
        plistlib.dump({
            "CFBundleDevelopmentRegion": "en",
            "CFBundleExecutable": "TagMySpool",
            "CFBundleIconFile": "AppIcon",
            "CFBundleIdentifier": "local.tagmyspool",
            "CFBundleName": "TagMySpool",
            "CFBundlePackageType": "APPL",
            "CFBundleShortVersionString": "1.0.0",
            "LSMinimumSystemVersion": "14.0",
            "NSHighResolutionCapable": True,
        }, handle)

    subprocess.run(["swiftc", "-parse-as-library", "-O", "-swift-version", "5",
                    "-target", "arm64-apple-macos14.0",
                    str(ROOT / "mac/TagMySpool.swift"), "-o", str(macos / "TagMySpool")], check=True)
    subprocess.run(["codesign", "--force", "--sign", "-", str(APP)], check=True)
    print(f"Creata {APP}")


if __name__ == "__main__":
    main()
