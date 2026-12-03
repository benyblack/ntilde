#!/usr/bin/env bash
# Reads a PR's changed paths (newline-separated) on stdin and prints exactly one line, run=true or
# run=false, saying whether ci.yml's terminfo self-tests must run: the sharded node tests and the
# terminfo checks of the Script self-tests, Query publication guards, Terminfo real-bundle replay
# and Owned private clipboard controls. Always exits 0. Run from the repository root: it reads the
# terminfo scripts with `git grep`.
#
# The counterpart of dotnet-gate-paths.sh. Those tests are most of CI's runner time and its
# longest jobs, and most PRs change app code they never read. A PR runs them when it changes:
#   - anything under scripts/ (the terminfo scripts themselves, the shard runner and the helpers
#     they import), docs/qa/ (the evidence they rederive), the root package.json or
#     package-lock.json, a .gitattributes, ci.yml, a terminfo-*.yml workflow or .github/actions/;
#   - or any other file a terminfo script or its Python checks (scripts/terminfo/, scripts/terminfo-*,
#     scripts/tests/terminfo_*) name: its exact path, or its directory followed by a
#     quote (`'tests/.../Golden/shared/' + name + '.png'`). The tests read a few dozen app and
#     test files this way, mostly source guards that pin a parser or pane method by name.
# A run of the whole suite with every file access logged (2026-12-03, 565 files) read nothing
# outside those two rules. The rule reads the scripts at the PR's head, so a test that starts
# naming a new file is covered by the same PR. A read the rule cannot see (a path built from
# parts, with no literal directory) is caught by the full runs: every CI run on a push to main
# (Markdown-only pushes start none), the nightly schedule and manual runs always run everything,
# as does an empty or unreadable diff.
#
# Tested by scripts/tests/terminfo_gate_paths_tests.py.
set -u

changed="$(cat)"
changed="$(grep -v '^[[:space:]]*$' <<<"$changed" || true)"

if [[ -z "$changed" ]]; then
  echo "run=true"
  exit 0
fi

# Git quotes a path with unusual characters ("scripts/terminfo/caf\303\251.test.mjs"), which the
# prefixes below would not see, so any quoted path runs the tests. So does a .gitattributes at any
# depth: it can change a checked-out fixture's bytes (line endings, filters) without touching it,
# and the font publication checks its fixture's SHA-256.
# Here-string, not `echo | grep`: a long list would make echo take SIGPIPE under pipefail.
if grep -qE '^("|scripts/|docs/qa/|package(-lock)?\.json$|(.*/)?\.gitattributes$|\.github/workflows/ci\.ya?ml$|\.github/workflows/terminfo-[^/]+\.ya?ml$|\.github/actions/)' <<<"$changed"; then
  echo "run=true"
  exit 0
fi

# One fixed-string pattern per changed path, plus its directory followed by each quote character.
patterns="$(while IFS= read -r path; do
  printf '%s\n' "$path"
  dir="${path%/*}"
  if [[ "$dir" != "$path" ]]; then
    printf "%s/'\n%s/\"\n%s/\`\n" "$dir" "$dir" "$dir"
  fi
done <<<"$changed")"

# Not this gate's own test, whose cases name paths precisely so that they do NOT match. Patterns on
# stdin (`-f -`), not process substitution: native git.exe under Git Bash cannot open /dev/fd paths.
if printf '%s\n' "$patterns" | git grep -q -F -f - -- 'scripts/terminfo/*' 'scripts/terminfo-*' 'scripts/tests/terminfo_*' \
    ':!scripts/tests/terminfo_gate_paths_tests.py'; then
  echo "run=true"
else
  status=$?
  # 1 is "no match"; anything else (not a repository, unreadable) must not skip the tests.
  if [[ $status -eq 1 ]]; then echo "run=false"; else echo "run=true"; fi
fi
exit 0
