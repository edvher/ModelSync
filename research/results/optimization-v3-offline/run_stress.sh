#!/usr/bin/env bash
# Runs the predeclared stress design of the selection-only study, one process per design point
# and selector family, each under a heap limit and a time limit. A process that runs out of
# memory or time is a result: it is written to failures.csv with its arms, never retried with
# a larger limit and never dropped.
#
#   run_stress.sh <cli> <out-dir> [seeds=5] [max-elements=10000] [heap-limit-hex=0x100000000] [timeout-s=180]
#
# <cli> is how the research CLI is started, e.g. "dotnet run --no-build --project src/ModelSync.Research.Cli --"
# or "dotnet /path/to/modelsync-research.dll". No provider is used; nothing is sent anywhere.
set -u
CLI="$1"; OUT="$2"; SEEDS="${3:-5}"; MAXN="${4:-10000}"; HEAP="${5:-0x100000000}"; LIMIT="${6:-180}"
mkdir -p "$OUT/parts"
FAMILIES=(
  "v1-selector:operation-guided,state-scoped,operation-guided-compact,state-compact"
  "single-task:changed-only,changed-compact"
  "v2-selector:operation-guided-typed,operation-guided-hybrid,state-scoped-v2"
)
$CLI benchmark stress-design --seeds "$SEEDS" --max-elements "$MAXN" > "$OUT/design.txt"
echo "spec,selector_family,arms,status,exit_code,seconds" > "$OUT/failures.csv"
: > "$OUT/selection.csv"
n=0
grep -v '^#' "$OUT/design.txt" | while read -r spec; do
  n=$((n+1))
  for group in "${FAMILIES[@]}"; do
    name="${group%%:*}"; arms="${group#*:}"; part="$OUT/parts/$n-$name"
    start=$(date +%s)
    DOTNET_GCHeapHardLimit="$HEAP" timeout "$LIMIT" $CLI benchmark select --cases stress --stress "$spec" --direct --summary-only \
      --methods "$arms" --out "$part" > "$part.log" 2>&1
    code=$?
    secs=$(( $(date +%s) - start ))
    if [ $code -eq 0 ] && [ -f "$part/selection.csv" ]; then
      if [ ! -s "$OUT/selection.csv" ]; then head -1 "$part/selection.csv" > "$OUT/selection.csv"; fi
      tail -n +2 "$part/selection.csv" >> "$OUT/selection.csv"
    else
      status="FAILED"; [ $code -eq 124 ] && status="TIMEOUT"; grep -q "Out of memory" "$part.log" && status="OUT_OF_MEMORY"
      echo "\"$spec\",$name,\"$arms\",$status,$code,$secs" >> "$OUT/failures.csv"
    fi
  done
done
rm -rf "$OUT/parts"
{ echo "cpus=$(nproc)"; grep MemTotal /proc/meminfo; echo "heap_limit=$HEAP"; echo "timeout_s=$LIMIT"; echo "seeds=$SEEDS"; echo "max_elements=$MAXN"; dotnet --version | sed 's/^/dotnet=/'; } > "$OUT/environment.txt"
