#!/usr/bin/env bash
# Publish the CLI and the render path with Native AOT, run both beside builds on the normal
# runtime, and fail when they differ: in the converted RDL, the engine's verdict on it, the scan
# report, or the PDF, CSV, Excel and RTF renders. What the comparisons leave out, because it
# differs between any two runs, is told in tools/Majorsilence.Crystal.AotSmoke.
#
# The AOT compiler warns about reflection in the packages this repo uses (the render engine,
# Irony, System.Data). Whether any of it matters shows only when the native build runs.
#
# Needs the .NET 11 SDK and a C++ linker (Visual Studio's C++ tools; clang on Linux; Xcode's
# command line tools on macOS), and the public corpus: download-test-rpts.sh --download-only.
#
# Usage:
#   ./scripts/compare-aot.sh [<rpt-dir>]      default: tests/rpt-corpus

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CORPUS="${1:-$REPO_ROOT/tests/rpt-corpus}"
if [ -z "$(find "$CORPUS" -name '*.rpt' -print -quit 2>/dev/null)" ]; then
    echo "error: no .rpt files under $CORPUS (run scripts/download-test-rpts.sh --download-only)" >&2
    exit 2
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

CLI="$REPO_ROOT/src/Majorsilence.Crystal.Cli"
SMOKE="$REPO_ROOT/tools/Majorsilence.Crystal.AotSmoke"

# publish <jit|aot> <name> <project> [options]: each has its own artifacts folder, so that
# the two kinds never share build output.
publish() {
    local kind="$1" name="$2" project="$3"; shift 3
    echo "publishing $name ($kind) ..."
    dotnet publish "$project" -c Release -f net11.0 --use-current-runtime --nologo -v q \
        --artifacts-path "$WORK/build-$kind-$name" -o "$WORK/$kind-$name" "$@" \
        > "$WORK/$kind-$name.log" 2>&1 || { cat "$WORK/$kind-$name.log" >&2; return 1; }
}

both() {
    publish jit "$1" "$2" --self-contained false
    publish aot "$1" "$2" -p:PublishAot=true
}

# set -e does not see a background job fail; waiting for each one does.
both cli "$CLI" & cli=$!
both smoke "$SMOKE" & smoke=$!
wait "$cli"
wait "$smoke"

# Our own code must stay free of trim and AOT warnings. A package's are expected, and come as
# one line naming its assembly.
if cat "$WORK"/aot-*.log | grep -E 'IL[23][0-9]{3}' \
    | grep -vE "Assembly '" ; then own=1; else own=0; fi
if cat "$WORK"/aot-*.log | grep -E "Assembly 'Majorsilence\.Crystal"; then own=1; fi
if [ "$own" = 1 ]; then
    echo "error: trim or AOT warnings in this repo's code" >&2
    exit 1
fi

run() {
    local kind="$1"
    "$WORK/$kind-cli/crystalcli" convert "$CORPUS" -o "$WORK/rdl-$kind" -r > "$WORK/convert-$kind.txt"
    "$WORK/$kind-cli/crystalcli" verify "$WORK/rdl-$kind" --json "$WORK/verify-$kind.json" > "$WORK/verify-$kind.txt"
    "$WORK/$kind-cli/crystalcli" scan "$CORPUS" --json "$WORK/scan-$kind.json" > "$WORK/scan-$kind.txt"
    echo "$kind: $(grep '^converted' "$WORK/convert-$kind.txt")"
    echo "$kind: $(grep '^verified' "$WORK/verify-$kind.txt")"
    echo "$kind: $(grep '^scanned' "$WORK/scan-$kind.txt")"
    # Not inside an echo, which would hide a failed render.
    "$WORK/$kind-smoke/aotsmoke" render "$CORPUS" "$WORK/renders-$kind" | sed "s/^/$kind: /"
}

run jit & jit=$!
run aot & aot=$!
wait "$jit"
wait "$aot"

diff -r "$WORK/rdl-jit" "$WORK/rdl-aot"
diff "$WORK/verify-jit.json" "$WORK/verify-aot.json"
"$WORK/jit-smoke/aotsmoke" compare-scan "$WORK/scan-jit.json" "$WORK/scan-aot.json"
"$WORK/jit-smoke/aotsmoke" compare "$WORK/renders-jit" "$WORK/renders-aot"
echo "Native AOT output matches the normal runtime's"
