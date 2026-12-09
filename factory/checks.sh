#!/usr/bin/env bash
# The repo's deterministic checks: build and test everything that exists.
# Usage: bash factory/checks.sh <dir>     (default: current directory)
# Exit code 0 = all checks passed, non-zero = something failed.
# The factory gate always runs the MAIN checkout's copy of this file,
# so a job branch cannot change the checks it is judged by.

set -u
dir="${1:-.}"
cd "$dir" || { echo "checks: cannot cd to $dir"; exit 2; }

failed=0
ran=0

step() { echo; echo "=== $*"; }

# ---------- .NET ----------
sln=$(ls *.slnx *.sln 2>/dev/null | head -n 1)
if [ -n "$sln" ]; then
  ran=1
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "checks: found $sln but dotnet is not installed"; failed=1
  else
    step "dotnet build $sln"
    dotnet build "$sln" --nologo -v quiet -warnaserror || failed=1
    if [ $failed -eq 0 ]; then
      step "dotnet test $sln"
      dotnet test "$sln" --nologo --no-build -v quiet || failed=1
    fi
  fi
fi

# ---------- Python ----------
# Every package under python/ that has a tests/ folder gets pytest.
py=""
for cand in python3 python py; do
  if command -v "$cand" >/dev/null 2>&1 && "$cand" -c "import sys" >/dev/null 2>&1; then
    py="$cand"; break
  fi
done

for pkg in python/*/; do
  [ -d "${pkg}tests" ] || continue
  ran=1
  if [ -z "$py" ]; then
    echo "checks: ${pkg} has tests but no working Python interpreter was found"; failed=1; continue
  fi
  step "pytest ${pkg}"
  (cd "$pkg" && "$py" -m pytest -q) || failed=1
done

# ---------- Web ----------
if [ -f web/package.json ]; then
  ran=1
  if ! command -v npm >/dev/null 2>&1; then
    echo "checks: web/package.json exists but Node.js/npm is not installed (need Node >= 22.12)"; failed=1
  else
    step "npm ci (web)"
    if (cd web && npm ci --ignore-scripts --no-audit --no-fund); then
      step "npm run check (web)"
      (cd web && npm run check) || failed=1
    else
      failed=1
    fi
  fi
fi

echo
if [ $ran -eq 0 ]; then
  echo "CHECKS: NOTHING TO RUN (no solution, no python/*/tests and no web/package.json yet)"
  exit 0
fi
if [ $failed -eq 0 ]; then echo "CHECKS: PASS"; else echo "CHECKS: FAIL"; fi
exit $failed
