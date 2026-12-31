#!/usr/bin/env python3
"""Verify that the black-box verifier contains zero references to internal app projects, assemblies, or DB files."""
import os
import re
import sys

VERIFIER_DIR = os.path.dirname(os.path.abspath(__file__))
VERIFIER_TEST_DIR = os.path.join(VERIFIER_DIR, "ColdChainPulse.Verifier.Tests")

FORBIDDEN_PATTERNS = [
    ("ProjectReference", re.compile(r"<ProjectReference\b", re.IGNORECASE)),
    ("DirectAssemblyReference", re.compile(r"<Reference\b|HintPath\b", re.IGNORECASE)),
    ("DynamicAssemblyLoad", re.compile(r"\bAssembly\.Load", re.IGNORECASE)),
    ("InternalNamespaceWeb", re.compile(r"\busing\s+ColdChainPulse\.Web\b")),
    ("InternalNamespaceAlt", re.compile(r"\busing\s+ColdChainPulse\.Alt\b")),
    ("InternalDbContext", re.compile(r"\bColdChainDbContext\b")),
    ("InternalServiceClass", re.compile(r"\bColdChainOperationsService\b")),
    ("InternalAltRepo", re.compile(r"\bAltColdChainRepository\b")),
    ("DirectSqliteAccess", re.compile(r"\bMicrosoft\.Data\.Sqlite\b|\bSqliteConnection\b")),
    ("DirectDbPathEnv", re.compile(r"\bCOLDCHAIN_DB_PATH\b")),
]

FORBIDDEN_PYTHON_PATTERNS = [
    ("DirectSqlite3", re.compile(r"\bimport\s+sqlite3\b|\bfrom\s+sqlite3\b")),
    ("DirectDbPathEnv", re.compile(r"\bCOLDCHAIN_DB_PATH\b")),
    ("InternalNamespace", re.compile(r"\bColdChainPulse\.(Web|Alt)\b")),
]

violations = []
for root, dirs, files in os.walk(VERIFIER_TEST_DIR):
    dirs[:] = [d for d in dirs if d not in ("bin", "obj", "TestResults")]
    for fn in files:
        if not fn.endswith((".cs", ".csproj")):
            continue
        path = os.path.join(root, fn)
        with open(path, "r", encoding="utf-8", errors="ignore") as f:
            content = f.read()
        for label, rx in FORBIDDEN_PATTERNS:
            if rx.search(content):
                violations.append((os.path.relpath(path, VERIFIER_DIR), label))

for fn in sorted(os.listdir(VERIFIER_DIR)):
    if not fn.endswith(".py") or fn == os.path.basename(__file__):
        continue
    path = os.path.join(VERIFIER_DIR, fn)
    with open(path, "r", encoding="utf-8", errors="ignore") as f:
        content = f.read()
    for label, rx in FORBIDDEN_PYTHON_PATTERNS:
        if rx.search(content):
            violations.append((fn, label))

if violations:
    print("BLACK-BOX PURITY CHECK FAILED:")
    for rel, label in violations:
        print(f"  - {rel}: forbidden pattern '{label}'")
    sys.exit(1)

print("BLACK-BOX PURITY CHECK PASSED: 0 internal project/assembly/namespace/DB references found.")
