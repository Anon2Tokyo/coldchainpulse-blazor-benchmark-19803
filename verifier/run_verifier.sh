#!/usr/bin/env bash
set -euo pipefail

if [[ -d "$HOME/.dotnet" ]]; then
  export PATH="$HOME/.dotnet:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

TARGET="${1:-reference_solution}"
PORT="${VERIFY_PORT:-5088}"
SKIP_PLAYWRIGHT="${SKIP_PLAYWRIGHT:-0}"
SKIP_PERSISTENCE="${SKIP_PERSISTENCE:-0}"
SCREENSHOT_DIR="${PLAYWRIGHT_SCREENSHOT_DIR:-}"

if [[ "$TARGET" == "workspace" ]]; then
  PROJECT_PATH="$REPO_ROOT/workspace/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj"
  TARGET_LABEL="workspace"
elif [[ "$TARGET" == "reference_solution" ]]; then
  PROJECT_PATH="$REPO_ROOT/reference_solution/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj"
  TARGET_LABEL="reference_solution"
elif [[ "$TARGET" == "reference_solution_alt" ]]; then
  PROJECT_PATH="$REPO_ROOT/reference_solution_alt/src/ColdChainPulse.Alt/ColdChainPulse.Alt.csproj"
  TARGET_LABEL="reference_solution_alt"
elif [[ -f "$TARGET" ]]; then
  PROJECT_PATH="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$TARGET")"
  TARGET_LABEL="$(basename "$PROJECT_PATH" .csproj)"
else
  echo "Unknown target: $TARGET" >&2
  exit 2
fi

REPORT_JSON="${REPORT_JSON:-/tmp/verifier_report_${TARGET_LABEL}.json}"
JUNIT_XML="${JUNIT_XML:-/tmp/verifier_junit_${TARGET_LABEL}.xml}"
PW_REPORT="${PLAYWRIGHT_REPORT_PATH:-/tmp/playwright_report_${TARGET_LABEL}.json}"
REPORT_JSON="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$REPORT_JSON")"
JUNIT_XML="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$JUNIT_XML")"
PW_REPORT="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$PW_REPORT")"
mkdir -p "$(dirname "$REPORT_JSON")" "$(dirname "$JUNIT_XML")" "$(dirname "$PW_REPORT")"
rm -f "$JUNIT_XML" "$PW_REPORT"

PROJECT_DIR="$(dirname "$PROJECT_PATH")"
ASSEMBLY_NAME="$(basename "$PROJECT_PATH" .csproj)"
PUB_DIR="$(mktemp -d /tmp/coldchain_pub_XXXXXX)"
DLL_PATH="$PUB_DIR/${ASSEMBLY_NAME}.dll"

python3 "$SCRIPT_DIR/check_blackbox_purity.py"

TMP_DB="$(mktemp /tmp/coldchain_verify_XXXXXX.db)"
rm -f "$TMP_DB" "${TMP_DB}-wal" "${TMP_DB}-shm"
APP_LOG="$(mktemp /tmp/coldchain_app_XXXXXX.log)"
PERSIST_STATE="$(mktemp /tmp/coldchain_persist_XXXXXX.json)"
APP_PID=""

stop_target() {
  if [[ -n "$APP_PID" ]] && kill -0 "$APP_PID" 2>/dev/null; then
    kill "$APP_PID" 2>/dev/null || true
    wait "$APP_PID" 2>/dev/null || true
  fi
  APP_PID=""
}

start_target() {
  (
    cd "$PUB_DIR"
    COLDCHAIN_DB_PATH="$TMP_DB" \
    SEED=42 \
    ASPNETCORE_CONTENTROOT="$PUB_DIR" \
    ASPNETCORE_URLS="http://127.0.0.1:${PORT}" \
      exec dotnet "$DLL_PATH"
  ) > "$APP_LOG" 2>&1 &
  APP_PID=$!

  local ready=0
  for _ in $(seq 1 60); do
    if ! kill -0 "$APP_PID" 2>/dev/null; then
      echo "[Verifier] Target process exited unexpectedly:" >&2
      cat "$APP_LOG" >&2
      return 1
    fi
    if curl -sf "http://127.0.0.1:${PORT}/healthz" >/dev/null 2>&1; then
      ready=1
      break
    fi
    sleep 0.5
  done
  if [[ "$ready" -ne 1 ]]; then
    echo "[Verifier] Timed out waiting for /healthz" >&2
    cat "$APP_LOG" >&2
    return 1
  fi
  return 0
}

cleanup() {
  stop_target
  rm -rf "$PUB_DIR" "$TMP_DB" "${TMP_DB}-wal" "${TMP_DB}-shm" "$APP_LOG" "$PERSIST_STATE"
}
trap cleanup EXIT

echo "[Verifier] Building target: ${TARGET_LABEL}"
dotnet publish "$PROJECT_PATH" --configuration Release -p:TreatWarningsAsErrors=true -o "$PUB_DIR" --nologo -v quiet

echo "[Verifier] Starting target on http://127.0.0.1:${PORT} with isolated DB (SEED=42)"
start_target

# Verify exact SEED=42 initial counts before mutating tests run
SEED_SUMMARY="$(curl -sf "http://127.0.0.1:${PORT}/api/dashboard/summary")"
python3 - "$SEED_SUMMARY" << 'PYEOF'
import json, sys
d = json.loads(sys.argv[1])
assert d["totalZones"] == 3 and d["totalBatches"] == 12 and d["totalReadings"] == 36, (
    f"SEED=42 initial count mismatch: {d}"
)
print(f"[Verifier] SEED=42 exact initial state verified (zones=3, batches=12, readings=36)")
PYEOF

echo "[Verifier] Target is healthy. Running xUnit black-box suite..."
set +e
VERIFY_BASE_URL="http://127.0.0.1:${PORT}" dotnet test \
  "$SCRIPT_DIR/ColdChainPulse.Verifier.Tests/ColdChainPulse.Verifier.Tests.csproj" \
  --configuration Release --nologo \
  --logger "console;verbosity=normal" \
  --logger "junit;LogFilePath=${JUNIT_XML}"
XUNIT_RC=$?

PW_RC=0
if [[ "$SKIP_PLAYWRIGHT" != "1" ]]; then
  echo "[Verifier] Running Playwright Chromium E2E Blazor suite..."
  VERIFY_BASE_URL="http://127.0.0.1:${PORT}" \
  PLAYWRIGHT_REPORT_PATH="$PW_REPORT" \
  PLAYWRIGHT_SCREENSHOT_DIR="$SCREENSHOT_DIR" \
    python3 "$SCRIPT_DIR/playwright_verify.py"
  PW_RC=$?
fi

PERSIST_RC=0
if [[ "$SKIP_PERSISTENCE" != "1" && "$XUNIT_RC" -ne 0 ]]; then
  PERSIST_RC=-1
fi
if [[ "$SKIP_PERSISTENCE" != "1" && "$XUNIT_RC" -eq 0 ]]; then
  echo "[Verifier] Running SQLite restart-durability persistence check..."
  VERIFY_BASE_URL="http://127.0.0.1:${PORT}" PERSISTENCE_STATE_FILE="$PERSIST_STATE" \
    python3 "$SCRIPT_DIR/check_persistence.py" write
  PERSIST_RC=$?
  if [[ "$PERSIST_RC" -eq 0 ]]; then
    stop_target
    start_target
    START_RC=$?
    if [[ "$START_RC" -ne 0 ]]; then
      PERSIST_RC=1
    else
      VERIFY_BASE_URL="http://127.0.0.1:${PORT}" PERSISTENCE_STATE_FILE="$PERSIST_STATE" \
        python3 "$SCRIPT_DIR/check_persistence.py" verify
      PERSIST_RC=$?
    fi
  fi
fi
set -e

OVERALL_RC=0
if [[ "$XUNIT_RC" -ne 0 || "$PW_RC" -ne 0 || "$PERSIST_RC" -ne 0 ]]; then
  OVERALL_RC=1
fi

python3 - "$TARGET_LABEL" "$XUNIT_RC" "$PW_RC" "$PERSIST_RC" "$OVERALL_RC" "$JUNIT_XML" "$PW_REPORT" "$REPORT_JSON" "$SKIP_PLAYWRIGHT" << 'PYEOF'
import json, sys, xml.etree.ElementTree as ET, os, datetime

target, xunit_rc, pw_rc, persist_rc, overall_rc, junit_path, pw_path, out_path, skip_pw = sys.argv[1:]
xunit_summary = {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "cases": []}
if os.path.exists(junit_path):
    tree = ET.parse(junit_path)
    root = tree.getroot()
    for tc in root.iter("testcase"):
        name = tc.attrib.get("name", "")
        fail_el = tc.find("failure")
        err_el = tc.find("error")
        skip_el = tc.find("skipped")
        xunit_summary["total"] += 1
        if fail_el is not None or err_el is not None:
            xunit_summary["failed"] += 1
            active_el = fail_el if fail_el is not None else err_el
            msg = active_el.attrib.get("message") or (active_el.text or "failed")
            xunit_summary["cases"].append({"name": name, "status": "failed", "message": msg.strip()[:300]})
        elif skip_el is not None:
            xunit_summary["skipped"] += 1
            xunit_summary["cases"].append({"name": name, "status": "skipped"})
        else:
            xunit_summary["passed"] += 1
            xunit_summary["cases"].append({"name": name, "status": "passed"})

pw_summary = None
if skip_pw != "1" and os.path.exists(pw_path):
    with open(pw_path, encoding="utf-8") as f:
        pw_summary = json.load(f)

report = {
    "target": target,
    "timestamp_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "exit_code": int(overall_rc),
    "xunit_exit_code": int(xunit_rc),
    "playwright_exit_code": int(pw_rc),
    "persistence_exit_code": int(persist_rc),
    "xunit": xunit_summary,
    "playwright": pw_summary,
}
os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(report, f, ensure_ascii=False, indent=2)
print(f"[Verifier] Wrote report to {out_path} (exit_code={overall_rc}, xunit={xunit_summary['passed']}/{xunit_summary['total']} passed, persistence_rc={persist_rc})")
PYEOF

exit "$OVERALL_RC"
