#!/usr/bin/env bash
set -euo pipefail

if [[ -d "$HOME/.dotnet" ]]; then
  export PATH="$HOME/.dotnet:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
LOG_OUT="${1:-$REPO_ROOT/evidence/repro_startup_3x.log}"
mkdir -p "$(dirname "$LOG_OUT")"

main() {
echo "=== ColdChainPulse 3x Offline Cold-Start Reproducibility Check ==="
echo "Date UTC: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
echo "dotnet --version: $(dotnet --version)"
echo "SEED: 42"

PUB_BASE="$(mktemp -d /tmp/coldstart_pub_XXXXXX)"
ACTIVE_PID=""
ACTIVE_DB=""
ACTIVE_LOG=""
cleanup() {
  if [[ -n "$ACTIVE_PID" ]] && kill -0 "$ACTIVE_PID" 2>/dev/null; then
    kill "$ACTIVE_PID" 2>/dev/null || true
    wait "$ACTIVE_PID" 2>/dev/null || true
  fi
  if [[ -n "$PUB_BASE" ]]; then
    rm -rf -- "$PUB_BASE"
  fi
  if [[ -n "$ACTIVE_DB" ]]; then
    rm -f -- "$ACTIVE_DB" "${ACTIVE_DB}-wal" "${ACTIVE_DB}-shm"
  fi
  if [[ -n "$ACTIVE_LOG" ]]; then
    rm -f -- "$ACTIVE_LOG"
  fi
}
trap cleanup EXIT INT TERM

run_cold_start() {
  local label="$1"
  local pub_dir="$2"
  local assembly="$3"
  local port="$4"
  local run_idx="$5"
  local dll_path="$pub_dir/${assembly}.dll"

  local db
  db="$(mktemp /tmp/coldstart_${label}_${run_idx}_XXXXXX.db)"
  rm -f "$db" "${db}-wal" "${db}-shm"
  local applog
  applog="$(mktemp /tmp/coldstart_app_XXXXXX.log)"

  (
    cd "$pub_dir"
    COLDCHAIN_DB_PATH="$db" \
    SEED=42 \
    ASPNETCORE_CONTENTROOT="$pub_dir" \
    ASPNETCORE_URLS="http://127.0.0.1:${port}" \
      exec dotnet "$dll_path"
  ) > "$applog" 2>&1 &
  local pid=$!
  ACTIVE_PID="$pid"
  ACTIVE_DB="$db"
  ACTIVE_LOG="$applog"

  local ok=0
  for _ in $(seq 1 40); do
    if ! kill -0 "$pid" 2>/dev/null; then
      break
    fi
    if curl -sf "http://127.0.0.1:${port}/healthz" >/dev/null 2>&1; then
      ok=1
      break
    fi
    sleep 0.25
  done

  if [[ "$ok" -ne 1 ]]; then
    echo "[FAIL] ${label} run #${run_idx} failed to start"
    cat "$applog"
    kill "$pid" 2>/dev/null || true
    rm -f "$db" "${db}-wal" "${db}-shm" "$applog"
  ACTIVE_PID=""
  ACTIVE_DB=""
  ACTIVE_LOG=""
    exit 1
  fi

  local summary
  summary="$(curl -sf "http://127.0.0.1:${port}/api/dashboard/summary")"
  local zones batches readings
  zones="$(python3 -c 'import json,sys; d=json.loads(sys.argv[1]); print(d["totalZones"])' "$summary")"
  batches="$(python3 -c 'import json,sys; d=json.loads(sys.argv[1]); print(d["totalBatches"])' "$summary")"
  readings="$(python3 -c 'import json,sys; d=json.loads(sys.argv[1]); print(d["totalReadings"])' "$summary")"

  kill "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
  rm -f -- "$db" "${db}-wal" "${db}-shm" "$applog"
  ACTIVE_PID=""
  ACTIVE_DB=""
  ACTIVE_LOG=""

  if [[ "$zones" != "3" || "$batches" != "12" || "$readings" != "36" ]]; then
    echo "[FAIL] ${label} run #${run_idx} deterministic seed mismatch: zones=$zones batches=$batches readings=$readings"
    exit 1
  fi
  echo "[PASS] ${label} cold-start #${run_idx}: exit_code=0, healthz=200, zones=${zones}, batches=${batches}, readings=${readings}"
}

echo "[Build] Publishing workspace (Release, TreatWarningsAsErrors=true)..."
dotnet publish "$REPO_ROOT/workspace/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj" --configuration Release -p:TreatWarningsAsErrors=true -o "$PUB_BASE/workspace" --nologo -v quiet
echo "[Build] Publishing reference_solution (Release, TreatWarningsAsErrors=true)..."
dotnet publish "$REPO_ROOT/reference_solution/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj" --configuration Release -p:TreatWarningsAsErrors=true -o "$PUB_BASE/reference_solution" --nologo -v quiet
echo "[Build] Publishing reference_solution_alt (Release, TreatWarningsAsErrors=true)..."
dotnet publish "$REPO_ROOT/reference_solution_alt/src/ColdChainPulse.Alt/ColdChainPulse.Alt.csproj" --configuration Release -p:TreatWarningsAsErrors=true -o "$PUB_BASE/reference_solution_alt" --nologo -v quiet

for i in 1 2 3; do
  run_cold_start "workspace" "$PUB_BASE/workspace" "ColdChainPulse.Web" $((5110 + i)) "$i"
done

for i in 1 2 3; do
  run_cold_start "reference_solution" "$PUB_BASE/reference_solution" "ColdChainPulse.Web" $((5120 + i)) "$i"
done

for i in 1 2 3; do
  run_cold_start "reference_solution_alt" "$PUB_BASE/reference_solution_alt" "ColdChainPulse.Alt" $((5130 + i)) "$i"
done

echo "=== SUMMARY: 9/9 cold-starts PASSED (3/3 workspace + 3/3 reference_solution + 3/3 reference_solution_alt, exit_code=0) ==="
}

main 2>&1 | tee "$LOG_OUT"
