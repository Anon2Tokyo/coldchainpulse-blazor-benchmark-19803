#!/usr/bin/env bash
set -euo pipefail

if [[ -d "$HOME/.dotnet" ]]; then
  export PATH="$HOME/.dotnet:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
EVIDENCE_DIR="$REPO_ROOT/evidence"
mkdir -p "$EVIDENCE_DIR"

TMP_META_DIR="$(mktemp -d /tmp/meta_val_XXXXXX)"
NEG_RESULTS_DIR="$(mktemp -d /tmp/neg_results_XXXXXX)"
ACTIVE_TMP_COPY=""
cleanup() {
  rm -rf "$TMP_META_DIR" "$NEG_RESULTS_DIR"
  if [[ -n "$ACTIVE_TMP_COPY" ]]; then
    rm -rf "$ACTIVE_TMP_COPY"
  fi
}
trap cleanup EXIT

echo "=== STEP 1: Baseline Workspace Negative Verification (expected exit != 0) ==="
set +e
VERIFY_PORT=5090 \
REPORT_JSON="$EVIDENCE_DIR/baseline_fail_report.json" \
JUNIT_XML="$TMP_META_DIR/baseline_junit.xml" \
PLAYWRIGHT_REPORT_PATH="$TMP_META_DIR/baseline_pw.json" \
  bash "$REPO_ROOT/verifier/run_verifier.sh" workspace
BASE_RC=$?
set -e
if [[ "$BASE_RC" -eq 0 ]]; then
  echo "[ERROR] Baseline workspace unexpectedly passed verifier!" >&2
  exit 1
fi
echo "[OK] Baseline workspace failed as expected (exit_code=$BASE_RC)"

echo "=== STEP 2: Primary Reference Solution Positive Verification (expected exit 0) ==="
VERIFY_PORT=5091 \
REPORT_JSON="$EVIDENCE_DIR/oracle_pass_report.json" \
JUNIT_XML="$EVIDENCE_DIR/oracle_junit.xml" \
PLAYWRIGHT_REPORT_PATH="$EVIDENCE_DIR/playwright_report.json" \
  bash "$REPO_ROOT/verifier/run_verifier.sh" reference_solution

echo "=== STEP 3: Independent Alternative Reference Solution Verification (expected exit 0) ==="
VERIFY_PORT=5092 \
REPORT_JSON="$EVIDENCE_DIR/alt_solution_pass_report.json" \
JUNIT_XML="$TMP_META_DIR/alt_junit.xml" \
PLAYWRIGHT_REPORT_PATH="$TMP_META_DIR/alt_pw.json" \
  bash "$REPO_ROOT/verifier/run_verifier.sh" reference_solution_alt

echo "=== STEP 4: 5 Isolated Negative / Anti-Cheat Samples (expected 5/5 killed, kill_rate=1.0) ==="

NEG_DIFFS=(
  "negative_samples/neg_01_r1_silence_bypass_bug.diff"
  "negative_samples/neg_02_r2_sod_bypass.diff"
  "negative_samples/neg_03_r3_frozen_transfer_guard_bypass.diff"
  "negative_samples/neg_04_r4_csv_non_idempotent.diff"
  "negative_samples/neg_05_r5_signalr_no_broadcast_stub.diff"
)

idx=0
for diff_rel in "${NEG_DIFFS[@]}"; do
  idx=$((idx + 1))
  diff_name="$(basename "$diff_rel" .diff)"
  tmp_copy="$(mktemp -d /tmp/neg_mut_${idx}_XXXXXX)"
  ACTIVE_TMP_COPY="$tmp_copy"
  cp -a "$REPO_ROOT/reference_solution/." "$tmp_copy/"
  rm -rf "$tmp_copy/src/ColdChainPulse.Web/bin" "$tmp_copy/src/ColdChainPulse.Web/obj"
  (cd "$tmp_copy" && patch -p1 -F0 --batch --forward < "$REPO_ROOT/$diff_rel")
  set +e
  VERIFY_PORT=$((5092 + idx)) \
  SKIP_PLAYWRIGHT=1 \
  REPORT_JSON="$NEG_RESULTS_DIR/${diff_name}.json" \
  JUNIT_XML="$NEG_RESULTS_DIR/${diff_name}.xml" \
    bash "$REPO_ROOT/verifier/run_verifier.sh" "$tmp_copy/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj"
  rc=$?
  set -e
  rm -rf "$tmp_copy"
  ACTIVE_TMP_COPY=""
  if [[ "$rc" -eq 0 ]]; then
    echo "[ERROR] Negative sample ${diff_rel} SURVIVED verifier!" >&2
    exit 1
  fi
  echo "[KILLED] ${diff_rel} failed verifier as expected (exit_code=${rc})"
done

python3 - "$EVIDENCE_DIR" "$NEG_RESULTS_DIR" << 'PYEOF'
import json, pathlib, sys, datetime

ev_dir = pathlib.Path(sys.argv[1])
neg_dir = pathlib.Path(sys.argv[2])

baseline = json.loads((ev_dir / "baseline_fail_report.json").read_text(encoding="utf-8"))
oracle = json.loads((ev_dir / "oracle_pass_report.json").read_text(encoding="utf-8"))
alt = json.loads((ev_dir / "alt_solution_pass_report.json").read_text(encoding="utf-8"))

expected_diffs = sorted((ev_dir.parent / "negative_samples").glob("*.diff"))
neg_samples = []
for diff_p in expected_diffs:
    rep_p = neg_dir / f"{diff_p.stem}.json"
    if not rep_p.exists():
        neg_samples.append({
            "sample": f"negative_samples/{diff_p.name}",
            "exit_code": -1,
            "killed": False,
            "xunit_passed": 0,
            "xunit_failed": 0,
            "failed_tests": [],
            "error": "Verifier report missing (possible build failure)",
        })
        continue
    d = json.loads(rep_p.read_text(encoding="utf-8"))
    xunit = d.get("xunit") or {}
    failed_cases = [c["name"] for c in xunit.get("cases", []) if c["status"] == "failed"]
    xf = int(xunit.get("failed", 0))
    neg_samples.append({
        "sample": f"negative_samples/{diff_p.name}",
        "exit_code": d["exit_code"],
        "killed": (d["exit_code"] != 0 and xf >= 1),
        "xunit_passed": int(xunit.get("passed", 0)),
        "xunit_failed": xf,
        "failed_tests": failed_cases,
    })

killed_count = sum(1 for x in neg_samples if x["killed"])
total_neg = len(expected_diffs)
kill_rate = killed_count / total_neg if total_neg else 0.0

meta = {
    "generated_at_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "baseline_workspace": {
        "exit_code": baseline["exit_code"],
        "xunit_passed": baseline["xunit"]["passed"],
        "xunit_failed": baseline["xunit"]["failed"],
        "expected_fail": True,
        "ok": baseline["exit_code"] != 0,
    },
    "reference_solution": {
        "exit_code": oracle["exit_code"],
        "xunit_passed": oracle["xunit"]["passed"],
        "xunit_total": oracle["xunit"]["total"],
        "playwright_passed": bool((oracle.get("playwright") or {}).get("passed")),
        "ok": oracle["exit_code"] == 0,
    },
    "reference_solution_alt": {
        "exit_code": alt["exit_code"],
        "xunit_passed": alt["xunit"]["passed"],
        "xunit_total": alt["xunit"]["total"],
        "playwright_passed": bool((alt.get("playwright") or {}).get("passed")),
        "ok": alt["exit_code"] == 0,
    },
    "negative_samples": neg_samples,
    "negative_killed": killed_count,
    "negative_total": total_neg,
    "negative_kill_rate": kill_rate,
    "all_gates_passed": (
        baseline["exit_code"] != 0
        and oracle["exit_code"] == 0
        and alt["exit_code"] == 0
        and kill_rate == 1.0
    ),
}

out = ev_dir / "meta_validation_report.json"
out.write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")
print(f"[MetaValidation] Wrote {out} | negative_kill_rate={kill_rate} | all_gates_passed={meta['all_gates_passed']}")
if not meta["all_gates_passed"]:
    sys.exit(1)
PYEOF
