"""Recalculate the public fixture hashes after regenerating sample assets."""
import hashlib
import json
import struct
from pathlib import Path

root = Path(__file__).resolve().parents[1] / "samples"
entries = {}
for path in sorted((root / "library").rglob("*")):
    if path.is_file():
        data = path.read_bytes()
        entry = {"sizeBytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        if path.suffix in (".mp4", ".webm"):
            chunks = data[:65536] + data[-65536:]
            value = len(data) + sum(n for (n,) in struct.iter_unpack("<Q", chunks))
            entry["oshash"] = f"{value % 2**64:016x}"
        entries[path.relative_to(root / "library").as_posix()] = entry
(root / "manifest.json").write_text(json.dumps(entries, indent=2) + "\n")
