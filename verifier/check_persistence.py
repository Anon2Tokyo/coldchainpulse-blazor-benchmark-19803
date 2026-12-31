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
    # 1. R1: Configure a silence window on Zone 2
    code, zone = http_json("PUT", "/api/zones/2/silence-window", {
        "silenceStartUtc": "2027-03-01T00:00:00Z",
        "silenceEndUtc": "2027-03-01T06:00:00Z",
        "reason": "Persist-Probe",
        "operatorId": "persist-op-1",
    })
    assert code == 200 and zone.get("silenceReason") == "Persist-Probe", (
        f"Expected 200 setting Zone 2 silence window, got {code}: {zone}"
    )

    # 2. R2: Create a marker batch and transition to FreezeRequested (RowVersion 1 -> 2)
    code, batch = http_json("POST", "/api/batches", {
        "batchCode": "VAC-PERSIST-999",
        "vaccineName": "PersistenceCheckVax",
        "manufacturer": "ColdChainQA",
        "zoneId": 3,
        "vialCount": 250,
        "expiryDateUtc": "2027-10-01T00:00:00Z",
        "operatorId": "persist-op-1",
    })
    assert code == 201, f"Expected 201 creating persistence batch, got {code}: {batch}"
    batch_id = batch["id"]

    code, detail = http_json("POST", f"/api/batches/{batch_id}/freeze-request", {
        "requestedBy": "persist-op-1",
        "reason": "Restart durability probe",
        "expectedRowVersion": 1,
    })
    assert code == 200 and detail["status"] == "FreezeRequested" and detail["rowVersion"] == 2, (
        f"Expected FreezeRequested v2, got {code}: {detail}"
    )

    # 3. R3: Create a second batch and transfer Zone 3 -> Zone 2
    code, tr_batch = http_json("POST", "/api/batches", {
        "batchCode": "VAC-PERSIST-TR-998",
        "vaccineName": "PersistenceTransferVax",
        "manufacturer": "ColdChainQA",
        "zoneId": 3,
        "vialCount": 100,
        "expiryDateUtc": "2027-10-01T00:00:00Z",
        "operatorId": "persist-op-2",
    })
    assert code == 201, f"Expected 201 creating transfer persistence batch, got {code}: {tr_batch}"
    tr_batch_id = tr_batch["id"]

    code, tr_res = http_json("POST", f"/api/batches/{tr_batch_id}/transfer", {
        "targetZoneId": 2,
        "operatorId": "persist-op-2",
        "reason": "Restart transfer durability probe",
        "expectedRowVersion": 1,
    })
    assert code == 200 and tr_res["toZoneCode"] == "Z-FROZEN", (
        f"Expected 200 transferring batch to Z-FROZEN, got {code}: {tr_res}"
    )

    # 4. R4: Import a CSV row with deterministic Idempotency-Key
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

    # 5. R1 AlertRecords (suppressed warning + bypassed critical inside Zone 2 silence window)
    code, alert_batch = http_json("POST", "/api/batches", {
        "batchCode": "VAC-PERSIST-ALERT-997",
        "vaccineName": "PersistenceAlertVax",
        "manufacturer": "ColdChainQA",
        "zoneId": 2,
        "vialCount": 50,
        "expiryDateUtc": "2027-10-01T00:00:00Z",
        "operatorId": "persist-op-alert",
    })
    assert code == 201, f"Expected 201 creating alert persistence batch, got {code}: {alert_batch}"
    alert_batch_id = alert_batch["id"]

    code, warn_r = http_json("POST", f"/api/batches/{alert_batch_id}/readings", {
        "sensorId": 3,
        "temperatureC": -13.0,
        "humidityPct": 40.0,
        "inspector": "persist-op-alert",
        "notes": "Persist suppressed warning",
        "recordedAtUtc": "2027-03-01T01:00:00Z",
    })
    assert code == 201, f"Expected 201 posting suppressed warning, got {code}: {warn_r}"
    warn_reading_id = warn_r["id"]

    code, crit_r = http_json("POST", f"/api/batches/{alert_batch_id}/readings", {
        "sensorId": 3,
        "temperatureC": -5.0,
        "humidityPct": 40.0,
        "inspector": "persist-op-alert",
        "notes": "Persist bypassed critical",
        "recordedAtUtc": "2027-03-01T02:00:00Z",
    })
    assert code == 201, f"Expected 201 posting bypassed critical, got {code}: {crit_r}"
    crit_reading_id = crit_r["id"]

    # 6. SensorCalibrations durability probe
    code, sensors_before = http_json("GET", "/api/sensors")
    assert code == 200, f"Expected 200 listing sensors, got {code}: {sensors_before}"
    s1_before = next(s for s in sensors_before if s["id"] == 1)
    cal_before_count = s1_before.get("calibrationCount", 0)

    code, cal_res = http_json("POST", "/api/sensors/1/calibrations", {
        "offsetC": 0.03,
        "technician": "persist-tech",
        "notes": "Restart calibration durability probe",
    })
    assert code == 201, f"Expected 201 creating sensor calibration, got {code}: {cal_res}"

    with open(STATE_FILE, "w", encoding="utf-8") as f:
        json.dump({
            "batchId": batch_id,
            "trBatchId": tr_batch_id,
            "idemKey": idem_key,
            "csvBody": csv_body,
            "contentHash": imp["contentHash"],
            "warnReadingId": warn_reading_id,
            "critReadingId": crit_reading_id,
            "calBeforeCount": cal_before_count,
        }, f)
    print(f"[Persistence] WRITE phase OK (R1 silence + R2 batchId={batch_id} v2 + R3 trBatchId={tr_batch_id} + R4 idemKey={idem_key})")


def phase_verify():
    with open(STATE_FILE, "r", encoding="utf-8") as f:
        st = json.load(f)
    batch_id = st["batchId"]
    tr_batch_id = st["trBatchId"]
    idem_key = st["idemKey"]
    csv_body = st["csvBody"]

    # 1. R1 silence window survived restart
    code, zone = http_json("GET", "/api/zones/2")
    assert code == 200 and zone.get("silenceReason") == "Persist-Probe", (
        f"Zone 2 silence window lost after restart: {code} {zone}"
    )
    # Clean up silence window
    http_json("PUT", "/api/zones/2/silence-window", {
        "silenceStartUtc": None, "silenceEndUtc": None, "reason": None, "operatorId": "persist-op-1"
    })

    # 2. R2 FreezeRequested state + FreezeRequestedBy SoD survived restart
    code, detail = http_json("GET", f"/api/batches/{batch_id}")
    assert code == 200, f"Batch {batch_id} lost after process restart (status={code})!"
    assert detail["batchCode"] == "VAC-PERSIST-999", f"Unexpected batchCode: {detail}"
    assert detail["status"] == "FreezeRequested", f"Batch status lost after restart: {detail['status']}"
    assert detail["rowVersion"] == 2, f"RowVersion lost after restart: {detail['rowVersion']}"

    code, sod_err = http_json("POST", f"/api/batches/{batch_id}/freeze-review", {
        "reviewerId": "persist-op-1",
        "approve": True,
        "notes": "Post-restart self-approval must fail SoD",
        "expectedRowVersion": 2,
    })
    assert code == 409, f"SoD FreezeRequestedBy lost after restart! Expected 409, got {code}: {sod_err}"

    # 3. R3 transfer state & history survived restart
    code, tr_detail = http_json("GET", f"/api/batches/{tr_batch_id}")
    assert code == 200 and tr_detail["zoneId"] == 2 and tr_detail["rowVersion"] == 2, (
        f"Transferred batch state lost after restart: {code} {tr_detail}"
    )
    code, transfers = http_json("GET", f"/api/batches/{tr_batch_id}/transfers")
    assert code == 200 and len(transfers) >= 1 and transfers[0]["toZoneCode"] == "Z-FROZEN", (
        f"Transfer audit trail lost after restart: {code} {transfers}"
    )

    # 4. R4 Idempotency-Key survived restart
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

    # 5. R1 AlertRecords (suppressed warning + bypassed critical) survived restart
    code, alerts = http_json("GET", "/api/alerts?includeSuppressed=true")
    assert code == 200 and isinstance(alerts, list), f"Failed to fetch alerts after restart: {code} {alerts}"
    warn_alert = next((a for a in alerts if a.get("readingId") == st["warnReadingId"]), None)
    crit_alert = next((a for a in alerts if a.get("readingId") == st["critReadingId"]), None)
    assert warn_alert is not None and warn_alert.get("suppressedBySilence") is True and warn_alert.get("silenceBypassed") is False and warn_alert.get("severity") == "Warning", (
        f"Suppressed warning alert lost or mutated after restart: {warn_alert}"
    )
    assert crit_alert is not None and crit_alert.get("suppressedBySilence") is False and crit_alert.get("silenceBypassed") is True and crit_alert.get("severity") == "Critical", (
        f"Bypassed critical alert lost or mutated after restart: {crit_alert}"
    )

    # 6. SensorCalibrations survived restart
    code, sensors_after = http_json("GET", "/api/sensors")
    assert code == 200 and isinstance(sensors_after, list), f"Failed to fetch sensors after restart: {code} {sensors_after}"
    s1_after = next(s for s in sensors_after if s["id"] == 1)
    assert s1_after.get("calibrationCount", 0) >= st["calBeforeCount"] + 1, (
        f"Sensor calibration lost after restart: before={st['calBeforeCount']}, after={s1_after.get('calibrationCount')}"
    )

    # 7. AuditLogs survived restart
    code, logs = http_json("GET", "/api/audit-logs?limit=50")
    assert code == 200 and isinstance(logs, list) and len(logs) >= 1, (
        f"Audit logs missing after restart: {code} {logs}"
    )
    assert any(
        any(tok in (a.get("actor") or "") for tok in ("persist-op-1", "persist-op-2", "persist-tech"))
        or any(tok in (a.get("summary") or a.get("details") or "") for tok in ("Persist-Probe", "VAC-PERSIST-999", "VAC-PERSIST-TR-998"))
        for a in logs
    ), f"Expected write-phase audit log entry after restart, got: {logs[:10]}"

    print(f"[Persistence] VERIFY phase OK (R1 silence + R2 SoD + R3 transfer + R4 Idempotency-Key + R1 AlertRecords + SensorCalibrations + AuditLogs persisted across restart)")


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
