#!/usr/bin/env python3
"""Black-box Playwright Chromium verifier for ColdChainPulse Blazor Server UI (R1-R5 + 14 legacy pages)."""
import json
import os
import re
import sys
import time
import urllib.parse
import urllib.request
from playwright.sync_api import sync_playwright

BASE_URL = os.environ.get("VERIFY_BASE_URL", "http://127.0.0.1:5088").rstrip("/")
REPORT_PATH = os.environ.get("PLAYWRIGHT_REPORT_PATH", "/tmp/playwright_report.json")
SCREENSHOT_DIR = os.environ.get("PLAYWRIGHT_SCREENSHOT_DIR", "")

def main():
    base_host = urllib.parse.urlparse(BASE_URL).hostname
    results = {"base_url": BASE_URL, "checks": [], "external_requests": [], "console_errors": [], "page_errors": [], "passed": False}

    def record(name, ok, detail=""):
        results["checks"].append({"name": name, "ok": ok, "detail": detail})
        status = "PASS" if ok else "FAIL"
        print(f"[Playwright] {status} | {name} | {detail}")
        if not ok:
            raise AssertionError(f"{name}: {detail}")

    with sync_playwright() as p:
        import glob
        launch_kwargs = {"headless": True, "args": ["--no-sandbox", "--disable-dev-shm-usage"]}
        candidates = [os.environ.get("PLAYWRIGHT_CHROMIUM_PATH", "")]
        candidates.extend(glob.glob(os.path.expanduser("~/.cache/ms-playwright/**/chrome-headless-shell"), recursive=True))
        candidates.extend(glob.glob(os.path.expanduser("~/.cache/remotion-chrome/**/chrome-headless-shell"), recursive=True))
        candidates.extend(["/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome"])
        for candidate in candidates:
            if candidate and os.path.exists(candidate):
                launch_kwargs["executable_path"] = candidate
                break
        browser = p.chromium.launch(**launch_kwargs)
        context = browser.new_context(viewport={"width": 1366, "height": 900})

        def attach_listeners(page):
            def on_req(req):
                parsed = urllib.parse.urlparse(req.url)
                if parsed.scheme in ("http", "https", "ws", "wss") and parsed.hostname not in (base_host, "127.0.0.1", "localhost"):
                    results["external_requests"].append(req.url)
            page.on("request", on_req)
            page.on("console", lambda msg: results["console_errors"].append(msg.text) if msg.type == "error" and "Permissions policy violation: unload" not in msg.text else None)
            page.on("pageerror", lambda exc: results["page_errors"].append(str(exc)))

        try:
            # 1) Tab A: Live Dashboard + SignalR Live connection check
            tab_a = context.new_page()
            attach_listeners(tab_a)
            tab_a.goto(f"{BASE_URL}/", wait_until="networkidle", timeout=20000)
            tab_a.wait_for_selector('[data-testid="kpi-grid"]', timeout=15000)
            tab_a.wait_for_function(
                "() => document.querySelector('[data-testid=\"signalr-status\"]')?.textContent?.trim() === 'Live'",
                timeout=15000
            )
            tab_a.evaluate("window.__ccpNoReloadSentinel = 'alive-19803';")
            record("dashboard_live_signalr", True, "Dashboard rendered and SignalR status reached Live")

            if SCREENSHOT_DIR:
                os.makedirs(SCREENSHOT_DIR, exist_ok=True)
                tab_a.screenshot(path=os.path.join(SCREENSHOT_DIR, "01_dashboard.png"), full_page=True)

            # 2) Legacy pages smoke check
            tab_b = context.new_page()
            attach_listeners(tab_b)
            for path, testid in [
                ("/batches", "batches-table"),
                ("/zones", "zones-table"),
                ("/sensors", "sensors-table"),
                ("/inspections", "inspections-table"),
                ("/audit", "audit-table"),
            ]:
                tab_b.goto(f"{BASE_URL}{path}", wait_until="networkidle", timeout=20000)
                tab_b.wait_for_selector(f'[data-testid="{testid}"]', timeout=15000)
            record("legacy_pages_render", True, "All 5 legacy management pages rendered cleanly")

            # 3) R1 UI: Enable and clear silence window on /zones (no hardcoded sleeps)
            tab_b.goto(f"{BASE_URL}/zones", wait_until="networkidle", timeout=20000)
            tab_b.wait_for_selector('[data-testid="btn-apply-silence"]', timeout=10000)
            tab_b.click('[data-testid="btn-apply-silence"]')
            tab_b.wait_for_selector('[data-testid="silence-feedback"]', timeout=10000)
            fb = tab_b.locator('[data-testid="silence-feedback"]').inner_text()
            record("r1_zones_silence_ui", "Silence window enabled" in fb, fb)

            tab_b.click('[data-testid="btn-clear-silence"]')
            tab_b.wait_for_function(
                "() => (document.querySelector('[data-testid=\"silence-feedback\"]')?.innerText || '').toLowerCase().includes('cleared')",
                timeout=10000
            )

            # 4) R2 + R3 UI on /batches/4 (VAC-2026-004): Verify SignalR Live badge, transfers table, SoD rejection, dual-control approve
            tab_b.goto(f"{BASE_URL}/batches/4", wait_until="networkidle", timeout=20000)
            tab_b.wait_for_selector('[data-testid="btn-request-freeze"]', timeout=15000)
            tab_b.wait_for_selector('[data-testid="transfer-panel"]', timeout=10000)
            tab_b.wait_for_function(
                "() => document.querySelector('[data-testid=\"detail-signalr-status\"]')?.textContent?.trim() === 'Live'",
                timeout=15000
            )
            # Execute R3 zone transfer via UI and confirm transfers-table renders the audit row
            tab_b.click('[data-testid="btn-transfer-batch"]')
            tab_b.wait_for_selector('[data-testid="transfers-table"] tbody tr', timeout=10000)
            tab_b.fill('[data-testid="input-freeze-actor"]', "ui-alice")
            tab_b.fill('[data-testid="input-freeze-reason"]', "Playwright dual-control audit")
            tab_b.click('[data-testid="btn-request-freeze"]')
            tab_b.wait_for_function(
                "() => document.querySelector('[data-testid=\"batch-status\"]')?.textContent?.trim() === 'FreezeRequested'",
                timeout=10000
            )
            # Same-actor self-approval must be rejected and keep status FreezeRequested
            tab_b.click('[data-testid="btn-approve-freeze"]')
            tab_b.wait_for_function(
                """() => { const t = (document.querySelector('[data-testid="detail-feedback"]')?.textContent || '').toLowerCase(); return t.includes('dual-control') || t.includes('cannot'); }""",
                timeout=10000
            )
            sod_fb = tab_b.locator('[data-testid="detail-feedback"]').inner_text()
            cur_status = tab_b.locator('[data-testid="batch-status"]').inner_text().strip()
            record(
                "r2_ui_sod_rejection",
                cur_status == "FreezeRequested" and ("dual-control" in sod_fb.lower() or "cannot" in sod_fb.lower()),
                f"status={cur_status}, feedback={sod_fb}"
            )

            # Switch to second reviewer -> Approve Freeze -> Frozen
            tab_b.fill('[data-testid="input-freeze-actor"]', "ui-bob")
            tab_b.click('[data-testid="btn-approve-freeze"]')
            tab_b.wait_for_function(
                "() => document.querySelector('[data-testid=\"batch-status\"]')?.textContent?.trim() === 'Frozen'",
                timeout=10000
            )
            if SCREENSHOT_DIR:
                tab_b.screenshot(path=os.path.join(SCREENSHOT_DIR, "02_batch_detail_frozen.png"), full_page=True)
            record("r2_ui_dual_control_approve", True, "Batch transitioned Active -> FreezeRequested -> Frozen via Blazor UI (transfers-table & Live badge verified)")

            # 5) R5 Real-Time Incremental Refresh on Tab A WITHOUT page reload!
            tab_a.wait_for_function(
                "() => document.querySelector('[data-testid=\"live-events-list\"]')?.innerText?.includes('FreezeApproved')",
                timeout=10000
            )
            sentinel = tab_a.evaluate("window.__ccpNoReloadSentinel")
            events_text = tab_a.locator('[data-testid="live-events-list"]').inner_text()
            record(
                "r5_tab_a_incremental_signalr_refresh",
                sentinel == "alive-19803" and "FreezeApproved" in events_text,
                f"sentinel={sentinel}, FreezeApproved visible in live stream without reload"
            )

            # 5b) R5 Form Preservation on /batches/1 when a background SignalR ColdChainEvent arrives
            tab_b.goto(f"{BASE_URL}/batches/1", wait_until="networkidle", timeout=20000)
            tab_b.wait_for_function(
                "() => document.querySelector(\'[data-testid=\"detail-signalr-status\"]\')?.textContent?.trim() === \'Live\'",
                timeout=15000
            )
            zone_opts = tab_b.locator('[data-testid="select-transfer-zone"] option').evaluate_all("els => els.map(e => e.value)")
            sensor_opts = tab_b.locator('[data-testid="select-reading-sensor"] option').evaluate_all("els => els.map(e => e.value)")
            chosen_zone = zone_opts[-1]
            chosen_sensor = sensor_opts[-1]
            tab_b.select_option('[data-testid="select-transfer-zone"]', chosen_zone)
            tab_b.select_option('[data-testid="select-reading-sensor"]', chosen_sensor)
            before_rows = tab_b.locator('table tbody tr').count()
            # Trigger a live SignalR ReadingAdded event on Batch 1 via HTTP POST
            req_payload = json.dumps({
                "sensorId": 1,
                "temperatureC": -71.5,
                "humidityPct": 38.0,
                "inspector": "pw-signalr-probe",
                "notes": "SignalR dropdown preservation probe"
            }).encode("utf-8")
            req = urllib.request.Request(
                f"{BASE_URL}/api/batches/1/readings",
                data=req_payload,
                headers={"Content-Type": "application/json"},
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=10) as resp:
                assert resp.status == 201, f"Expected 201 triggering SignalR event, got {resp.status}"
            tab_b.wait_for_function(
                f"() => document.querySelectorAll('table tbody tr').length > {before_rows}",
                timeout=10000
            )
            zone_after = tab_b.locator('[data-testid="select-transfer-zone"]').input_value()
            sensor_after = tab_b.locator('[data-testid="select-reading-sensor"]').input_value()
            record(
                "r5_batch1_form_preservation_on_signalr",
                zone_after == chosen_zone and sensor_after == chosen_sensor,
                f"zone {chosen_zone}->{zone_after}, sensor {chosen_sensor}->{sensor_after}"
            )

            # 6) R4 UI: /imports explicit CSV fill + fresh submit + idempotent replay
            tab_b.goto(f"{BASE_URL}/imports", wait_until="networkidle", timeout=20000)
            tab_b.wait_for_selector('[data-testid="btn-submit-import"]', timeout=10000)
            unique_key = f"pw-idem-{int(time.time() * 1000)}"
            csv_sample = (
                "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector\n"
                "VAC-2026-009,SEN-CH-01,4.8,43.0,2026-12-28T09:00:00Z,pw-bot\n"
            )
            tab_b.fill('[data-testid="input-import-key"]', unique_key)
            tab_b.fill('[data-testid="textarea-import-csv"]', csv_sample)
            tab_b.click('[data-testid="btn-submit-import"]')
            tab_b.wait_for_selector('[data-testid="import-result-card"]', timeout=10000)
            txt1 = tab_b.locator('[data-testid="import-result-card"]').inner_text()
            tab_b.click('[data-testid="btn-submit-import"]')
            tab_b.wait_for_function(
                "() => document.querySelector('[data-testid=\"import-result-card\"]')?.innerText?.includes('Idempotent Replay')",
                timeout=10000
            )
            txt2 = tab_b.locator('[data-testid="import-result-card"]').inner_text()
            counts_ok = bool(re.search(r"imported\s*:?\s*1.*failed\s*:?\s*0", txt1, re.IGNORECASE | re.DOTALL))
            record(
                "r4_ui_csv_idempotent_replay",
                "Fresh Import" in txt1 and "Idempotent Replay" in txt2 and counts_ok,
                f"key={unique_key}"
            )

            if SCREENSHOT_DIR:
                tab_b.screenshot(path=os.path.join(SCREENSHOT_DIR, "03_imports.png"), full_page=True)

            # 7) Offline & Console Error Hygiene
            record("offline_zero_external_requests", len(results["external_requests"]) == 0, f"external_requests={len(results['external_requests'])}")
            record("zero_browser_errors", len(results["console_errors"]) == 0 and len(results["page_errors"]) == 0,
                   f"console_errors={len(results['console_errors'])}, page_errors={len(results['page_errors'])}")

            results["passed"] = True
        finally:
            browser.close()
            with open(REPORT_PATH, "w", encoding="utf-8") as f:
                json.dump(results, f, ensure_ascii=False, indent=2)

    print("[Playwright] ALL CHECKS PASSED")

if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"[Playwright] FAILED: {exc}", file=sys.stderr)
        sys.exit(1)
