#!/usr/bin/env bash
# Smoke-tests a built mermaid CLI: renders diagrams from a file and from stdin, draws one as text, and checks the exit codes.
# Usage: build/smoke-cli.sh <command that runs the CLI>...
#   build/smoke-cli.sh "$PWD"/.artifacts/publish/Mermaider.Cli/release_osx-arm64/Mermaider.Cli
#   build/smoke-cli.sh dotnet "$PWD"/.artifacts/bin/Mermaider.Cli/release_net11.0/Mermaider.Cli.dll
# Set EXPECTED_VERSION to the package version (0.5.0, 0.5.1-canary.0.3) and --version must print exactly that.
# Exit codes of the CLI: 0 rendered, 1 bad diagram syntax, a missing file or a bad option, 2 an SVG or unexpected error.
# Runs on bash 3.2 (macOS) and Git Bash (Windows).
set -euo pipefail

if [ "$#" -eq 0 ]; then
  echo "usage: $0 <command that runs the CLI>..." >&2
  exit 2
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"

fail() { echo "SMOKE FAILED: $*" >&2; exit 1; }

# Runs the CLI with the given arguments and stdin from $stdin_from (default: empty); sets $out and $code.
stdin_from=/dev/null
run() {
  set +e
  out="$("$@" 2>&1 < "$stdin_from")"
  code=$?
  set -e
  # `dotnet dnx` on macOS prints this notice before the CLI starts; it is not the CLI's output.
  out="$(printf '%s\n' "$out" | grep -v '^Skipping NuGet package signature verification\.$' || true)"
  printf '$ %s\n%s\n[exit %s]\n' "$*" "$(printf '%s' "$out" | head -c 400)" "$code"
}

printf 'graph TD\n  A[Start] --> B{Ok?}\n  B -->|yes| C[Go]\n  B -->|no| D[Stop]\n' > flow.mmd
printf 'sequenceDiagram\n  Alice->>Bob: hi\n  Bob-->>Alice: hello\n' > seq.mmd
printf 'classDiagram\n  Animal <|-- Dog\n' > cls.mmd
printf 'pie title Pets\n  "Dogs" : 3\n  "Cats" : 2\n' > pie.mmd
printf 'this is not a diagram\n' > bad.mmd

run "$@" --version
[ "$code" -eq 0 ] || fail "--version should exit 0"
[ -n "$out" ] || fail "--version should print a version"
case "$out" in 0.0.0*) fail "--version printed the assembly version $out, not the package version" ;; esac
if [ -n "${EXPECTED_VERSION:-}" ] && [ "$out" != "$EXPECTED_VERSION" ]; then
  fail "--version printed $out, expected $EXPECTED_VERSION"
fi

run "$@" --list-themes
[ "$code" -eq 0 ] || fail "--list-themes should exit 0"
case "$out" in *"dracula"*) ;; *) fail "--list-themes should list dracula" ;; esac

# From a file, positionally and with -o; several diagram types, so the AOT build is exercised beyond one renderer.
for f in flow seq cls pie; do
  run "$@" "$f.mmd"
  [ "$code" -eq 0 ] || fail "$f.mmd should render and exit 0"
  case "$out" in "<svg"*) ;; *) fail "$f.mmd should write an svg" ;; esac
done
run "$@" flow.mmd -t dracula --style blueprint -o out.svg
[ "$code" -eq 0 ] || fail "-o should exit 0"
[ -s out.svg ] || fail "-o should write the file"
case "$(head -c 4 out.svg)" in "<svg") ;; *) fail "-o should write an svg" ;; esac

# From stdin.
stdin_from=flow.mmd
run "$@"
[ "$code" -eq 0 ] || fail "stdin should render and exit 0"
case "$out" in "<svg"*) ;; *) fail "stdin should write an svg" ;; esac
stdin_from=/dev/null

# As text.
run "$@" flow.mmd --ascii
[ "$code" -eq 0 ] || fail "--ascii should exit 0"
case "$out" in *"Start"*) ;; *) fail "--ascii should draw the node text" ;; esac
case "$out" in "<svg"*) fail "--ascii should not write an svg" ;; esac

# Bad syntax, a missing file and a bad option all exit 1.
run "$@" bad.mmd
[ "$code" -eq 1 ] || fail "bad syntax should exit 1"
case "$out" in *"Parse error"*) ;; *) fail "bad syntax should say Parse error" ;; esac
run "$@" nosuchfile.mmd
[ "$code" -eq 1 ] || fail "a missing file should exit 1"
run "$@" flow.mmd --tint 9
[ "$code" -eq 1 ] || fail "a bad option value should exit 1"
case "$out" in *"--tint expects"*) ;; *) fail "a bad option value should say what it expects" ;; esac

# --ascii on a diagram type with no text form is an unexpected error: exit 2.
run "$@" seq.mmd --ascii
[ "$code" -eq 2 ] || fail "--ascii on a sequence diagram should exit 2"

echo "smoke ok"
