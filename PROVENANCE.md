# Provenance, Data Compliance & AI Training/Evaluation License Grant

## 1. Originality & Authorship
- **Project**: ColdChainPulse (`.NET 8 + Blazor Server` Requirement Change Benchmark, Order `#19803`)
- **Author**: Original clean-room engineering implementation created specifically for this benchmark delivery.
- **Codebase**: 100% original C#, Razor/Blazor, CSS, Python, and Bash scripts across `workspace/`, `reference_solution/`, `reference_solution_alt/`, `verifier/`, `negative_samples/`, and `scripts/`. No proprietary, leaked, or unlicensed third-party source code is included.

## 2. Synthetic Data & Privacy Hygiene
- All cold-chain zones (`Z-ULTRA`, `Z-FROZEN`, `Z-CHILL`), sensor codes (`SEN-UL-01..SEN-CH-03`), vaccine batch codes (`VAC-2026-001..012`), synthetic manufacturers (`NordicBio Labs`, `Helios Vax`, `Veridian Pharma`), operator IDs (`op-lin`, `op-chen`, `op-park`, `op-sato`), and temperature telemetry are **100% deterministically synthesized** using `SEED=42`.
- Contains **zero real production data**, **zero PII / personal emails / phone numbers**, and **zero valid API keys, tokens, or credentials**.
- Runs **100% offline** with zero external CDN, font, or third-party API dependencies (verified by Playwright `external_requests == 0`).

## 3. Third-Party Open-Source Dependencies
All external packages are standard open-source libraries pinned by version in project files (`.csproj`) and installed via NuGet/PyPI under permissive licenses:
- `Microsoft.EntityFrameworkCore.Sqlite` (8.0.11) — MIT License
- `Microsoft.Data.Sqlite` (8.0.11) — MIT License
- `Microsoft.AspNetCore.SignalR.Client` (8.0.11) — MIT License
- `Microsoft.NET.Test.Sdk` (17.11.1) — MIT License
- `xunit` (2.9.2) & `xunit.runner.visualstudio` (2.8.2) — Apache-2.0 License
- `JunitXml.TestLogger` (4.1.0) — MIT License
- `playwright` (Python) — Apache-2.0 License

## 4. Explicit AI Training, Evaluation & Adaptation Grant
In addition to the MIT License in `LICENSE`, the author explicitly grants irrevocable, worldwide, royalty-free permission to use, reproduce, modify, adapt, redistribute, and create derivative works from all code, task specifications, test suites, synthetic datasets, and verification harnesses in this repository for **AI model training, fine-tuning, reinforcement learning, automated benchmarking, and evaluation**.
