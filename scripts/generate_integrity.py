#!/usr/bin/env python3
"""Generate or verify SHA256SUMS.txt and uniqueness_check.json for ColdChainPulse repository."""
import argparse
import datetime
import hashlib
import json
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
EXCLUDE_DIRS = {".git", "bin", "obj", "__pycache__", "TestResults", ".vs"}
EXCLUDE_FILES = {"SHA256SUMS.txt", "uniqueness_check.json"}

def collect_files():
    files = []
    for p in sorted(ROOT.rglob("*")):
        if not p.is_file():
            continue
        rel = p.relative_to(ROOT)
        if any(part in EXCLUDE_DIRS for part in rel.parts):
            continue
        if rel.name in EXCLUDE_FILES or rel.suffix in (".db", ".db-wal", ".db-shm"):
            continue
        files.append((rel.as_posix(), p))
    return files

def sha256_file(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()

def generate():
    files = collect_files()
    entries = []
    lines = []
    agg = hashlib.sha256()
    for rel, path in files:
        digest = sha256_file(path)
        size = path.stat().st_size
        entries.append({"path": rel, "sha256": digest, "bytes": size})
        lines.append(f"{digest}  {rel}\n")
        agg.update(f"{digest}:{rel}\n".encode("utf-8"))

    (ROOT / "SHA256SUMS.txt").write_text("".join(lines), encoding="utf-8", newline="\n")
    payload = {
        "task_id": 19803,
        "project": "ColdChainPulse",
        "stack": ".NET 8 + Blazor Server + EF Core + SQLite + SignalR",
        "generated_at_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "file_count": len(entries),
        "repository_fingerprint_sha256": agg.hexdigest(),
        "files": entries,
    }
    (ROOT / "uniqueness_check.json").write_text(
        json.dumps(payload, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    print(f"[Integrity] Generated SHA256SUMS.txt and uniqueness_check.json ({len(entries)} files, fingerprint={agg.hexdigest()[:16]}...)")

def verify():
    data = json.loads((ROOT / "uniqueness_check.json").read_text(encoding="utf-8"))
    expected = {e["path"]: e["sha256"] for e in data["files"]}
    actual = {rel: sha256_file(path) for rel, path in collect_files()}

    missing = sorted(set(expected) - set(actual))
    extra = sorted(set(actual) - set(expected))
    mismatched = sorted(k for k in (set(expected) & set(actual)) if expected[k] != actual[k])

    sums_path = ROOT / "SHA256SUMS.txt"
    if not sums_path.exists():
        print("[Integrity] FAILED: SHA256SUMS.txt missing", file=sys.stderr)
        sys.exit(1)
    sums_map = {}
    for line in sums_path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split("  ", 1)
        if len(parts) == 2:
            sums_map[parts[1]] = parts[0]
    if sums_map != actual:
        print("[Integrity] FAILED: SHA256SUMS.txt out of sync with repository files", file=sys.stderr)
        sys.exit(1)

    if missing or extra or mismatched:
        print(f"[Integrity] FAILED: missing={len(missing)}, extra={len(extra)}, mismatched={len(mismatched)}")
        for k in missing: print("  MISSING:", k)
        for k in extra: print("  EXTRA:", k)
        for k in mismatched: print("  MISMATCH:", k)
        sys.exit(1)

    agg = hashlib.sha256()
    for rel in sorted(actual):
        agg.update(f"{actual[rel]}:{rel}\n".encode("utf-8"))
    if data.get("file_count") != len(actual):
        print(f"[Integrity] FAILED: file_count mismatch (expected {data.get('file_count')}, actual {len(actual)})", file=sys.stderr)
        sys.exit(1)
    if data.get("repository_fingerprint_sha256") != agg.hexdigest():
        print("[Integrity] FAILED: repository_fingerprint_sha256 mismatch", file=sys.stderr)
        sys.exit(1)

    print(f"[Integrity] VERIFIED 100% parity ({len(actual)} files, 0 missing, 0 extra, 0 mismatches).")

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--verify", action="store_true")
    args = ap.parse_args()
    if args.verify:
        verify()
    else:
        generate()
