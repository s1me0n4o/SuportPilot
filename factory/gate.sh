#!/usr/bin/env bash
# Factory gate: decides deterministically whether a job branch may go to review.
# Run from the MAIN checkout:
#   bash factory/gate.sh <worktree> <output-file>
# Writes <output-file> with "GATE: PASS" or "GATE: FAIL" on its first line.
# Fails when:
#   - the worktree has uncommitted changes
#   - the branch changes a protected path (the factory itself)
#   - factory/checks.sh (the main checkout's copy) fails on the worktree

set -u
wt="${1:?usage: gate.sh <worktree> <output-file>}"
out="${2:?usage: gate.sh <worktree> <output-file>}"
repo=$(git rev-parse --show-toplevel) || exit 2

protected_re='^(factory/checks\.sh|factory/gate\.sh|\.claude/)'
reasons=""

dirty=$(git -C "$wt" status --porcelain)
[ -n "$dirty" ] && reasons="${reasons}- Uncommitted changes in the worktree:
\`\`\`
${dirty}
\`\`\`
"

touched=$(git -C "$wt" diff --name-only main...HEAD | grep -E "$protected_re")
[ -n "$touched" ] && reasons="${reasons}- The branch changes protected factory files (not allowed):
\`\`\`
${touched}
\`\`\`
"

log=$(bash "$repo/factory/checks.sh" "$wt" 2>&1)
rc=$?
[ $rc -ne 0 ] && reasons="${reasons}- factory/checks.sh failed (exit $rc). See the log below.
"

if [ -z "$reasons" ]; then verdict="GATE: PASS"; else verdict="GATE: FAIL"; fi

# Keep the log readable: the last 150 lines carry the failures.
log_tail=$(printf '%s\n' "$log" | tail -n 150)

{
  echo "$verdict"
  echo
  echo "# Gate"
  echo
  if [ -n "$reasons" ]; then echo "## Why it failed"; echo; printf '%s\n' "$reasons"; fi
  echo "## checks.sh output (last 150 lines)"
  echo
  echo '```'
  printf '%s\n' "$log_tail"
  echo '```'
} > "$out"

echo "$verdict"
[ "$verdict" = "GATE: PASS" ]
