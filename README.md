# ColdChainPulse — .NET 8 + Blazor Server Requirement Change Benchmark (`#19803`)

A self-contained, 100% original `.NET 8 + Blazor Server + EF Core + SQLite + SignalR` full-stack requirement-change benchmark task built for objective automated evaluation.

## Repository Structure

```text
.
├── TASK.md                         # Complete task specification (14 legacy features + R1–R5 + JSON/SignalR/UI schemas)
├── PROVENANCE.md                   # Authorship, synthetic data & AI training/eval grant
├── LICENSE                         # MIT License with explicit AI training/eval permission
├── Dockerfile                      # Pinned .NET 8.0.404 / ASP.NET 8.0.11 offline-runtime image (dynamic TARGET_PROJECT)
├── .dockerignore                   # Excludes build outputs, SQLite DBs, and test artifacts from container context
├── docker-compose.yml              # One-command coldchain-workspace, coldchain-reference & coldchain-alt services
├── workspace/                      # Untouched baseline (14 legacy features, R1–R5 unimplemented)
├── reference_solution/             # Primary reference solution (EF Core DbContextFactory + SignalR direct broadcaster)
├── reference_solution_alt/         # Independent alt solution (pure Microsoft.Data.Sqlite + Channel event pump)
├── verifier/                       # 100% black-box verifier (zero internal project/assembly/DB refs)
│   ├── ColdChainPulse.Verifier.Tests/  # 16 xUnit regression/API/concurrency/SignalR black-box tests
│   ├── playwright_verify.py            # Chromium E2E Blazor UI & dual-tab SignalR no-reload check
│   ├── check_persistence.py            # Pure HTTP restart-durability probe (blocks in-memory stubs)
│   ├── check_blackbox_purity.py        # Static guard asserting zero internal project/assembly/DB references
│   └── run_verifier.sh                 # One-command verifier runner (exact seed + xUnit + Playwright + persistence)
├── negative_samples/               # 5 isolated single-defect / anti-cheat diffs (R1–R5)
├── scripts/
│   ├── repro_cold_start_3x.sh      # 3x workspace + 3x reference_solution + 3x reference_solution_alt cold-start check
│   ├── run_meta_validation.sh      # Full matrix: baseline + oracle + alt + 5 negative kills
│   └── generate_integrity.py       # SHA256SUMS.txt & uniqueness_check.json generator/verifier
├── evidence/                       # Verbatim real-runtime logs and JSON/JUnit reports
├── SHA256SUMS.txt                  # File-level SHA-256 checksums
└── uniqueness_check.json           # Structured repository fingerprint manifest
```

## Acceptance Criteria Alignment

| AC | Requirement | Delivered Evidence |
| :--- | :--- | :--- |
| **AC-1** | Complete `.NET + Blazor` requirement-change task (`TASK.md`, `workspace/`, `reference_solution/`, `verifier/`) | All directories complete and build cleanly with `0` warnings under `TreatWarningsAsErrors=true` |
| **AC-2** | Independent startup & deterministic offline reproducibility | `scripts/repro_cold_start_3x.sh` (`9/9` cold starts pass with `SEED=42`), `Dockerfile` + `docker-compose.yml`, `evidence/repro_startup_3x.log` |
| **AC-3** | Independent black-box verifier covering regression, functionality, concurrency, latency, persistence & UI | `verifier/check_blackbox_purity.py`, 16 xUnit tests (incl. 8-way + 6-way optimistic lock race, SignalR zone/global broadcasts & latency), 10 Playwright Chromium checks (incl. dual-tab no-reload SignalR refresh), and restart-durability check (`check_persistence.py`) |
| **AC-4** | Incomplete/anti-cheat implementations fail; distinct valid implementations pass | Baseline fails (`exit_code=1`), 5/5 isolated negative diffs killed (`negative_kill_rate=1.0`), both EF Core (`reference_solution`) and pure ADO.NET + Channel (`reference_solution_alt`) pass 100% |
| **AC-5** | Provenance & license covering AI training, evaluation, and derivative adaptation | `PROVENANCE.md` + `LICENSE` (MIT + explicit AI training/evaluation/adaptation grant), 100% synthetic data, zero PII/credentials |

## Quickstart & Reproduction

Prerequisites: `.NET 8 SDK`, `Python 3.10+` with `playwright` and Chromium, `bash`, `curl`, and GNU `patch`.

```bash
# 1. Verify 3x offline cold-start reproducibility (9/9 across workspace, reference_solution, reference_solution_alt)
bash scripts/repro_cold_start_3x.sh

# 2. Run full meta-validation matrix (baseline fail + oracle pass + alt pass + 5/5 negative kills)
bash scripts/run_meta_validation.sh

# 3. Verify SHA-256 repository integrity
python3 scripts/generate_integrity.py --verify
```
