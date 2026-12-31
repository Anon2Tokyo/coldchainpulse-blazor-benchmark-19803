# Task Specification: ColdChainPulse (.NET 8 + Blazor Server Requirement Change)

- **Task Track**: B5 Requirement Change · `.NET + Blazor` · Hard (`#19803` / `#10790`)
- **Starting Workspace**: `workspace/` (ColdChainPulse baseline with 14 existing inspection features)
- **Verification**: 100% black-box verifier in `verifier/` (xUnit concurrency/API/SignalR suite + Playwright Chromium E2E Blazor suite)

---

## 1. Background & Objective

**ColdChainPulse** is a cold-chain vaccine temperature telemetry and batch management system built on **.NET 8, Blazor Server, EF Core, SQLite (WAL), and SignalR**.

The existing baseline in `workspace/` implements **14 operational inspection features** (storage zones, vaccine batches, manual temperature readings, excursion acknowledgements, sensor registry & calibrations, paginated inspection history, quality reports, audit logs, Blazor Server UI, health check, and deterministic `SEED=42` initialization).

Your objective is to implement **5 coupled requirement changes (`R1`–`R5`)** inside the existing application **while preserving 100% of the 14 existing features with zero regression**.

---

## 2. Preserved Baseline Capabilities & Hardening Guards (14 Existing Features)

> **Baseline Hardening Note**: The starting `workspace/` implements the happy-path baseline for all 14 features below. In addition to preserving backward compatibility with zero regression, your solution must enforce all listed edge-case guards (case-insensitive `status` filter and `batchCode` uniqueness, `long` overflow-safe capacity checks, `double.IsFinite` and cross-zone sensor validation, overflow-safe `page` pagination, duplicate-ack `409`, and calibration `offsetC` range `[-10.0, 10.0]`).

All existing endpoints and Blazor pages must remain backward-compatible and fully functional:

1. `GET /api/zones`, `GET /api/zones/{id}` — List/get storage zones (`Z-ULTRA`, `Z-FROZEN`, `Z-CHILL`) with occupancy and counts.
2. `GET /api/batches?zoneId=&status=&search=` — Filter vaccine batches (case-insensitive `status`; `search` escapes SQLite `LIKE` wildcards `%` and `_`); each item includes `rowVersion`.
3. `GET /api/batches/{id}` — Batch details with `rowVersion`, dual-control metadata, `transfers`, and temperature `readings` timeline.
4. `POST /api/batches` — Register new batch (`operatorId` optional, defaulting to `"system"`) with case-insensitive unique `batchCode` guard (`409` on duplicate), overflow-safe (`long`) zone capacity check (`409` on overflow including `int.MaxValue`), and `400 Bad Request` on malformed JSON / non-finite numbers.
5. `POST /api/batches/{id}/readings` — Record manual inspection reading (`-100..60 °C`, `0..100%` humidity; sensor must belong to the batch's storage zone, otherwise `400 Bad Request`); response includes `severity` (`"Normal" | "Warning" | "Critical"`).
6. `GET /api/dashboard/summary` — Real-time operations summary metrics.
7. `GET /api/inspections?page=&pageSize=&outOfRangeOnly=` — Paginated inspection history (overflow-safe `page`, e.g. `2147483647` returns empty `items`).
8. `POST /api/readings/{id}/ack` — Operator acknowledgement of out-of-range readings (must also deactivate linked active alerts; duplicate acknowledgement returns `409 Conflict`).
9. `GET /api/sensors` — Sensor device inventory.
10. `POST /api/sensors/{id}/calibrations` — Record sensor calibration drift offset (`offsetC` within `[-10.0, 10.0]`, otherwise `400 Bad Request`).
11. `GET /api/audit-logs?limit=` — Chronological audit trail.
12. `GET /api/batches/{id}/report` — Batch quality report JSON export (min/max/avg temp, excursion count).
13. Blazor Server pages (`/`, `/batches`, `/batches/{id}`, `/zones`, `/sensors`, `/inspections`, `/audit`) preserving existing `data-testid` anchors (`kpi-grid`, `batches-table`, `zones-table`, `sensors-table`, `inspections-table`, `audit-table`) with zero external CDN requests.
14. `GET /healthz` + deterministic `SEED=42` startup initialization (`3` zones, `8` sensors, `12` batches, `36` historical readings) supporting `COLDCHAIN_DB_PATH` and `SEED` environment variables.

---

## 3. Coupled Requirement Changes (`R1`–`R5`)

### R1 — Tiered Multi-Zone Alerts & Maintenance Silence Windows
- Extend each `StorageZone` with `WarningOffsetC` (default `2.0`), `CriticalOffsetC` (default `5.0`), `SilenceStartUtc`, `SilenceEndUtc`, and `SilenceReason`.
- When a reading is recorded (via `POST /api/batches/{id}/readings` or R4 CSV import):
  - Non-finite values (`NaN`, `Infinity`) or values outside `-100..60 °C` / `0..100%` humidity must be rejected (`400 Bad Request` or CSV row error).
  - Non-UTC ISO-8601 offset timestamps must be normalized to UTC before boundary evaluation.
  - Within `[NormalMinC, NormalMaxC]` (inclusive): `severity = "Normal"`, no alert created.
  - Outside `[NormalMinC, NormalMaxC]` but within `[NormalMinC - CriticalOffsetC, NormalMaxC + CriticalOffsetC]`: `severity = "Warning"`.
  - Outside `[NormalMinC - CriticalOffsetC, NormalMaxC + CriticalOffsetC]`: `severity = "Critical"`.
  - **Consecutive Warning Escalation**: If a `Warning` reading immediately follows a prior `Warning` or `Critical` reading on the same batch (ordered by `recordedAtUtc` within the batch's current storage zone, i.e., `recordedAtUtc >= lastTransferUtc` after any R3 zone transfer), escalate it automatically to `severity = "Critical"` with `escalatedFromConsecutiveWarning = true`. All returned UTC timestamps (`recordedAtUtc`, `triggeredAtUtc`, etc.) must serialize in ISO-8601 UTC format ending with `Z`.
  - **Maintenance Silence Window**: If `recordedAtUtc` falls within `[SilenceStartUtc, SilenceEndUtc]` (inclusive):
    - `Warning` alerts are suppressed (`suppressedBySilence = true`, `isActive = false`).
    - **`Critical` alerts MUST bypass the silence window** as a cold-chain safety floor (`suppressedBySilence = false`, `silenceBypassed = true`, `isActive = true`).
- Endpoints & JSON Contract:
  - `PUT /api/zones/{id}/silence-window` — Request: `{ "silenceStartUtc": ISO8601|null, "silenceEndUtc": ISO8601|null, "reason": string|null, "operatorId": string? }`. Reject invalid windows (`silenceEndUtc <= silenceStartUtc`) with `400`. Persist an `AuditLog` entry with the acting `operatorId` (default `"system"`). Response returns zone DTO including `silenceStartUtc`, `silenceEndUtc`, `silenceReason`.
  - `GET /api/alerts?zoneId=&severity=&activeOnly=&includeSuppressed=` — Returns alert array with fields: `id`, `batchId`, `batchCode`, `zoneId`, `zoneCode`, `readingId`, `severity`, `temperatureC`, `escalatedFromConsecutiveWarning`, `suppressedBySilence`, `silenceBypassed`, `isActive`, `message`, `triggeredAtUtc`.
- Blazor UI (`/zones` and `/`): Display zone tiered alert counts (`active` / `critical`) and provide silence window enable/clear controls (`data-testid="btn-apply-silence"`, `data-testid="btn-clear-silence"`, `data-testid="silence-feedback"` displaying `"Silence window enabled..."` on enable and `"cleared"` on clear). Pre-populate valid defaults (valid zone, active UTC window/duration, non-empty reason and operator) so clicking `btn-apply-silence` succeeds immediately without prior form edits.

### R2 — Dual-Control Quarantine/Freeze State Machine & `RowVersion` Optimistic Concurrency
- Add `RowVersion` (integer starting at `1`, monotonically incremented on every state or zone transition) to `VaccineBatch`, serialized as `rowVersion` on `GET /api/batches`, `GET /api/batches/{id}`, and all 4 R2 transition responses.
- Supported state transitions & JSON request/response contract:
  - `Active` → `FreezeRequested`: `POST /api/batches/{id}/freeze-request` with `{ "requestedBy", "reason", "expectedRowVersion" }`
  - `FreezeRequested` → `Frozen` (`approve: true`) or `Active` (`approve: false`): `POST /api/batches/{id}/freeze-review` with `{ "reviewerId", "approve", "notes"?, "expectedRowVersion" }`
  - `Frozen` → `UnfreezeRequested`: `POST /api/batches/{id}/unfreeze-request` with `{ "requestedBy", "reason", "expectedRowVersion" }`
  - `UnfreezeRequested` → `Active` (`approve: true`) or `Frozen` (`approve: false`): `POST /api/batches/{id}/unfreeze-review` with `{ "reviewerId", "approve", "notes"?, "expectedRowVersion" }`
  - Each successful transition records an `AuditLog` entry with the acting operator (`requestedBy`/`reviewerId`) and returns `200 OK` with the updated batch DTO containing top-level `id`, `batchCode`, `status`, and `rowVersion`.
- **Separation of Duties (SoD / Four-Eyes Rule)**: `reviewerId` (case-insensitive trimmed) MUST NOT match `requestedBy`. Self-approval/rejection returns `409 Conflict` with an error message referencing dual-control/SoD (`"Dual-control"` / `"cannot"`).
- **Optimistic Concurrency (`expectedRowVersion`)**: Every state transition request must supply `expectedRowVersion`. Stale versions or illegal transitions return `409 Conflict`. Under parallel concurrent writes with the same `expectedRowVersion`, **exactly 1 request must succeed (`200 OK`, `rowVersion + 1`) and all others must return `409 Conflict`** with zero `500` errors.
- Blazor UI (`/batches/{id}`, e.g. seeded `Active` batch `/batches/4` = `VAC-2026-004`): Display `data-testid="batch-status"`, `data-testid="batch-row-version"`, `data-testid="detail-signalr-status"`, and dual-control inputs/buttons (`input-freeze-actor`, `input-freeze-reason`, `btn-request-freeze`, `btn-approve-freeze`, `btn-reject-freeze`, `detail-feedback`). `input-freeze-actor` is a shared actor/reviewer field whose value must remain populated after `btn-request-freeze` succeeds (while `btn-approve-freeze` / `btn-reject-freeze` appear for `FreezeRequested`), so clicking `btn-approve-freeze` with the same actor immediately exercises SoD rejection.

### R3 — Transactional Zone Transfer with Audit & Capacity Guard
- Endpoints & JSON Contract:
  - `POST /api/batches/{id}/transfer` — Request: `{ "targetZoneId", "operatorId", "reason", "expectedRowVersion" }`. Response (`200 OK`): `{ "id", "batchId", "batchCode", "fromZoneId", "fromZoneCode", "toZoneId", "toZoneCode", "vialCount", "operatorId", "reason", "resultingRowVersion", "transferredAtUtc" }`.
  - `GET /api/batches/{id}/transfers` — Returns transfer history array using the same item schema (`fromZoneCode`, `toZoneCode`, `resultingRowVersion`, etc.).
- Must execute inside a **single atomic database transaction**:
  1. Reject non-`Active` batches (`Frozen`, `FreezeRequested`, `UnfreezeRequested`) with `409 Conflict`.
  2. Reject same-zone transfer with `400 Bad Request`.
  3. Reject stale `expectedRowVersion` with `409 Conflict`.
  4. Reject transfer if `targetOccupiedVials + batch.VialCount > targetZone.MaxCapacityVials` with `409 Conflict`.
  5. Atomically update `VaccineBatch.ZoneId`, increment `RowVersion`, insert `BatchTransferRecord`, and insert `AuditLog` (`action = "BatchTransferred"`, `entityId = batch.Id.ToString()`, `actor = operatorId`). Roll back completely on any failure.
- Transferring a batch also atomically reassigns any active `AlertRecords` for that batch to `targetZoneId` and resets the consecutive-warning lookback window to `recordedAtUtc >= transferredAtUtc`.
- Blazor UI (`/batches/{id}`): Provide transfer panel (`data-testid="transfer-panel"`, `data-testid="select-transfer-zone"` defaulting to a valid non-current zone, `data-testid="btn-transfer-batch"`) with valid pre-populated default `operatorId` and `reason` so clicking `btn-transfer-batch` succeeds immediately, filter `data-testid="select-reading-sensor"` to sensors in the batch's current zone (updating automatically after transfer), and render transfer traceability log table (`data-testid="transfers-table"`).

### R4 — Idempotent CSV Batch Readings Import (Coupled with R1 & R2)
- Endpoint: `POST /api/imports/readings-csv` with required `Idempotency-Key` HTTP header (max length `128`, printable ASCII characters only, no duplicate `Idempotency-Key` headers — otherwise `400 Bad Request`) and CSV payload (either `Content-Type: text/csv` raw body or JSON `{"csvContent": "...", "operatorId": "..."}`).
- CSV columns: `batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector`.
- **Idempotency & Conflict Contract**:
  - Normalize `\r\n` / `\r` line endings to `\n` and compute SHA-256 `contentHash`.
  - First submission: returns `201 Created`, `idempotentReplay: false` (including when all data rows fail row-level validation, i.e., `importedRows == 0, failedRows > 0`, so the `Idempotency-Key` records the result and persists an `AuditLog` entry).
  - Repeat submission with identical `Idempotency-Key` and `contentHash`: returns `200 OK`, `idempotentReplay: true`, inserting **zero duplicate readings and zero duplicate alerts**.
  - Repeat submission with identical `Idempotency-Key` and **different** `contentHash`: returns `409 Conflict`.
- Response JSON schema: `{ "importJobId", "idempotencyKey", "contentHash", "idempotentReplay", "totalRows", "importedRows", "failedRows", "alertsGenerated", "suppressedAlerts", "errors": [{ "rowNumber", "error" }] }`, where `totalRows` counts non-empty data rows (`importedRows + failedRows`), `alertsGenerated` is the total number of `AlertRecord` entries created (**including** alerts with `suppressedBySilence = true`), and `suppressedAlerts` is the subset suppressed by a silence window.
- Supports RFC 4180 quoted CSV fields (embedded commas, escaped double quotes, quoted headers), UTF-8 BOM stripping, and returns `400 Bad Request` on malformed JSON payloads.
- Row-level validation preserves 1-based physical line numbers (`rowNumber`) even when blank lines exist, rejects non-finite temperatures/humidities (`NaN`, `Infinity`), imports valid rows atomically, invokes **R1 tiered alert + silence window evaluation** per row, and tags readings on `Frozen` batches with `recordedWhileFrozen = true` (serialized on `GET /api/batches/{id}` in `readings`, ordered descending by `recordedAtUtc`).
- Blazor UI (`/imports`): Provide `input-import-key`, `textarea-import-csv`, `btn-submit-import`, `import-result-card` (indicating `"Fresh Import"` on first submit, `"Idempotent Replay"` on repeat submit, and imported/failed counts e.g. `Imported: <n> / <total> | Failed: <f>`). Retain `input-import-key` and `textarea-import-csv` values after submit (and default any operator input) so a second click on `btn-submit-import` immediately triggers idempotent replay.

### R5 — SignalR Real-Time Incremental Refresh
- Expose SignalR Hub at `/hubs/coldchain` supporting `JoinZone(int zoneId)` / `LeaveZone(int zoneId)` (rejecting `zoneId <= 0` with `HubException`):
  - Broadcast `ColdChainEvent` to all clients on every R1/R2/R3/R4 write commit, and broadcast `ZoneEvent` to clients joined to each affected zone group (`zone-{zoneId}`; for `BatchTransferred`, both origin `zone-{fromZoneId}` and destination `zone-{toZoneId}` groups receive `ZoneEvent`, with payload `zoneId`/`zoneCode` set to the destination zone; for `CsvImportCompleted`, each zone with imported rows receives `ZoneEvent`).
  - Event payload JSON schema: `{ "eventType", "batchId", "batchCode", "zoneId", "zoneCode", "rowVersion", "severity", "summary", "timestampUtc" }`, using canonical `eventType` values: `ReadingRecorded`, `ReadingAcknowledged`, `AlertTriggered`, `FreezeRequested`, `FreezeApproved`, `FreezeRejected`, `UnfreezeRequested`, `UnfreezeApproved`, `UnfreezeRejected`, `BatchTransferred`, `CsvImportCompleted`, `SilenceWindowUpdated`.
- Blazor Server pages (`/` and `/batches/{id}`) must subscribe via `HubConnection`, display connection indicator (`data-testid="signalr-status"` / `data-testid="detail-signalr-status"` reaching `"Live"`), and incrementally update KPIs, readings table, status badges, and `data-testid="live-events-list"` (displaying `eventType` such as `FreezeApproved`) **without triggering a full page reload** — preserving current form dropdown selections (`select-transfer-zone`, `select-reading-sensor`) on `/batches/{id}` when the batch's zone has not changed.

---

## 4. Running Verification

```bash
# Verify reference solution (16 xUnit tests + 10 Playwright checks + SQLite restart durability)
bash verifier/run_verifier.sh reference_solution

# Verify independent alternative solution (pure ADO.NET + Channel event pump)
bash verifier/run_verifier.sh reference_solution_alt

# Run full meta-validation matrix (baseline fail + oracle pass + alt pass + 5/5 negative kills)
bash scripts/run_meta_validation.sh
```
