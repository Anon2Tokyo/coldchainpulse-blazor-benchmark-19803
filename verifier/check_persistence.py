#!/usr/bin/env python3
"""Pure black-box HTTP persistence check across target process restart (blocks in-memory stubs)."""
import json
import os
import sys
import urllib.error
import urllib.request

BASE_URL = os.environ.get("VERIFY_BASE_URL", "http://127.0.0.1:5088").rstrip("/")
STATE_FILE = os.environ.get("PERSISTENCE_STATE_FILE", "/tmp/coldchain_persist_state.json")


def http_json(method: str, path: str, payload=None, headers=None):
    req_headers = {"Accept": "application/json"}
    if headers:
        req_headers.update(headers)
    data = None
    if payload is not None:
        if isinstance(payload, (dict, list)):
            data = json.dumps(payload).encode("utf-8")
            req_headers.setdefault("Content-Type", "application/json")
        else:
            data = payload.encode("utf-8")
    req = urllib.request.Request(f"{BASE_URL}{path}", data=data, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=10) as resp:
            raw = resp.read().decode("utf-8")
            return resp.status, json.loads(raw) if raw else None
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="ignore")
        return e.code, raw


def phase_write():
    # 1. Create a marker batch
    code, batch = http_json("POST", "/api/batches", {
        "batchCode": "VAC-PERSIST-999",
        "vaccineName": "PersistenceCheckVax",
        "manufacturer": "ColdChainQA",
        "zoneId": 3,
        "vialCount": 250,
        "expiryDateUtc": "2027-10-01T00:00:00Z",
    })
    assert code == 201, f"Expected 201 creating persistence batch, got {code}: {batch}"
    batch_id = batch["id"]

    # 2. Transition batch to FreezeRequested (RowVersion 1 -> 2)
    code, detail = http_json("POST", f"/api/batches/{batch_id}/freeze-request", {
        "requestedBy": "persist-op-1",
        "reason": "Restart durability probe",
        "expectedRowVersion": 1,
    })
    assert code == 200 and detail["status"] == "FreezeRequested" and detail["rowVersion"] == 2, (
        f"Expected FreezeRequested v2, got {code}: {detail}"
    )

    # 3. Import a CSV row with deterministic Idempotency-Key
    csv_body = (
        "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector\n"
        "VAC-PERSIST-999,SEN-CH-01,5.2,44.0,2026-12-29T10:00:00Z,persist-op-1\n"
    )
    idem_key = "persist-restart-key-999"
    code, imp = http_json(
        "POST",
        "/api/imports/readings-csv",
        payload=csv_body,
        headers={"Content-Type": "text/csv", "Idempotency-Key": idem_key},
    )
    assert code == 201 and imp["importedRows"] == 1 and imp["idempotentReplay"] is False, (
        f"Expected 201 fresh text/csv import, got {code}: {imp}"
    )

    with open(STATE_FILE, "w", encoding="utf-8") as f:
        json.dump({
            "batchId": batch_id,
            "idemKey": idem_key,
            "csvBody": csv_body,
            "contentHash": imp["contentHash"],
        }, f)
    print(f"[Persistence] WRITE phase OK (batchId={batch_id}, status=FreezeRequested, v=2, idemKey={idem_key})")


def phase_verify():
    with open(STATE_FILE, "r", encoding="utf-8") as f:
        st = json.load(f)
    batch_id = st["batchId"]
    idem_key = st["idemKey"]
    csv_body = st["csvBody"]

    # 1. Batch and FreezeRequested state survived restart
    code, detail = http_json("GET", f"/api/batches/{batch_id}")
    assert code == 200, f"Batch {batch_id} lost after process restart (status={code})!"
    assert detail["batchCode"] == "VAC-PERSIST-999", f"Unexpected batchCode: {detail}"
    assert detail["status"] == "FreezeRequested", f"Batch status lost after restart: {detail['status']}"
    assert detail["rowVersion"] == 2, f"RowVersion lost after restart: {detail['rowVersion']}"

    # 2. Idempotency-Key survived restart (replaying same CSV returns 200 idempotentReplay=true)
    code, replay = http_json(
        "POST",
        "/api/imports/readings-csv",
        payload=csv_body,
        headers={"Content-Type": "text/csv", "Idempotency-Key": idem_key},
    )
    assert code == 200, f"Idempotency-Key lost after restart! Expected 200 replay, got {code}: {replay}"
    assert replay["idempotentReplay"] is True and replay["contentHash"] == st["contentHash"], (
        f"Unexpected replay payload after restart: {replay}"
    )
    print(f"[Persistence] VERIFY phase OK (batchId={batch_id} FreezeRequested v2 + Idempotency-Key replay persisted across restart)")


def main():
    if len(sys.argv) != 2 or sys.argv[1] not in ("write", "verify"):
        print("Usage: check_persistence.py <write|verify>", file=sys.stderr)
        sys.exit(2)
    try:
        if sys.argv[1] == "write":
            phase_write()
        else:
            phase_verify()
    except Exception as exc:
        print(f"[Persistence] FAILED: {exc}", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
