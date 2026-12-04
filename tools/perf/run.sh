#!/bin/bash
# Resource benchmark for flextimed: see README.md next to this file.
#
#   tools/perf/run.sh                 build, measure, write results/<date>-<version>-<sha>.json
#   RECORD=1 NOTES="..." tools/perf/run.sh   ... and add a section to RESULTS.md
#
# Settings (environment):
#   RUNS=15             startup and sync runs per step
#   LISTEN_RUNS=3       listen processes, each an idle and a file-churn window
#   LISTEN_SECONDS=180  length of each listen window
#   WARMUP=20           seconds after listen starts before measuring
#   CHURN_FILES=20000   files written during the churn window
#   STEPS=startup,sync,listen
#   FLEXTIMED_ENV="K=V K2=V2"  extra environment for every flextimed run (variants)
#   WORK=$TMPDIR/flextime-perf       build output, fake home, logs
#   FLEXTIME_API_DIR=../flextime-api the API repo whose TestApi is the fake API
#
# Never talks to production: see "What is isolated" in README.md.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
work=${WORK:-${TMPDIR:-/tmp}/flextime-perf}
work=${work%/}

[ "$(uname -s)" = Darwin ] || { echo "macOS only." >&2; exit 1; }
[ -x /usr/bin/sandbox-exec ] || { echo "sandbox-exec is missing; the benchmark does not run without it." >&2; exit 1; }

api=${FLEXTIME_API_DIR:-}
if [ -z "$api" ]; then
    # A clone next to this one, or the meta repo's from a worktree.
    for candidate in "$repo/../flextime-api" "$repo/../../flextime-api"; do
        if [ -f "$candidate/Tests/Test.Unit.Measurements.Host/TestApi.cs" ]; then
            api=$(cd "$candidate" && pwd)
            break
        fi
    done
fi
[ -n "$api" ] && [ -f "$api/Tests/Test.Unit.Measurements.Host/TestApi.cs" ] \
    || { echo "flextime-api not found; set FLEXTIME_API_DIR." >&2; exit 1; }

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
mkdir -p "$work"
touch "$work/.metadata_never_index"

version=$(sed -n 's:.*<VersionPrefix>\(.*\)</VersionPrefix>.*:\1:p' "$repo/Directory.Build.props" | head -1)
commit=$(git -C "$repo" rev-parse HEAD)
short=$(git -C "$repo" rev-parse --short=7 HEAD)
dirty=0
[ -z "$(git -C "$repo" status --porcelain -- . ':!tools/perf')" ] || dirty=1
api_commit=$(git -C "$api" rev-parse HEAD)

echo "== build flextimed $version $short$([ $dirty = 1 ] && echo ' (dirty)')"
rm -rf "$work/publish"
dotnet publish "$repo/Flextime.Daemon" -c Release -r osx-arm64 -o "$work/publish" > "$work/publish.log" 2>&1 \
    || { tail -20 "$work/publish.log"; exit 1; }
binary="$work/publish/Flextime.Daemon"
echo "   $(stat -f %z "$binary") bytes"

echo "== build the fake API from flextime-api ${api_commit:0:7} (an export; the repo is not touched)"
rm -rf "$work/api-src"
mkdir -p "$work/api-src/_bench"
git -C "$api" archive HEAD | tar -x -C "$work/api-src"
cp -R "$here/ApiHost" "$work/api-src/_bench/ApiHost"
(cd "$work/api-src/_bench/ApiHost" && dotnet build -c Release) > "$work/api-build.log" 2>&1 \
    || { tail -20 "$work/api-build.log"; exit 1; }
host_dll=$(ls "$work"/api-src/_bench/ApiHost/bin/Release/*/ApiHost.dll | head -1)

echo "== synthetic history"
rm -rf "$work/home" "$work/run"
mkdir -p "$work/home" "$work/run"
python3 -I "$here/perf.py" gen "$work/home"

echo "== start the fake API"
# From an empty folder: the host's content root is the working directory,
# and there is no configuration file in it to read.
(cd "$work/run" && exec dotnet "$host_dll" "$work/run/ready" "$work/run/requests.jsonl") \
    > "$work/run/api.out" 2> "$work/run/api.err" &
host=$!
trap 'kill $host 2>/dev/null || true; wait $host 2>/dev/null || true' EXIT
for _ in $(seq 1 100); do
    [ -s "$work/run/ready" ] && break
    kill -0 $host 2>/dev/null || { cat "$work/run/api.err" >&2; exit 1; }
    sleep 0.2
done
uri=$(cat "$work/run/ready")
echo "   $uri"

mkdir -p "$here/results"
stamp=$(date -u +%Y-%m-%d)
out="$here/results/$stamp-$version-$short.json"
n=2
while [ -e "$out" ]; do
    out="$here/results/$stamp-$version-$short-$n.json"
    n=$((n + 1))
done

python3 -I "$here/perf.py" measure "$work/home" "$binary" "$out" \
    --api "$uri" --requests "$work/run/requests.jsonl" --work "$work/run" \
    --steps "${STEPS:-startup,sync,listen}" --runs "${RUNS:-15}" \
    --listen-runs "${LISTEN_RUNS:-3}" --listen-seconds "${LISTEN_SECONDS:-180}" \
    --warmup "${WARMUP:-20}" --churn-files "${CHURN_FILES:-20000}" \
    $(for kv in ${FLEXTIMED_ENV:-}; do printf -- '--env %s ' "$kv"; done) \
    --version "$version" --commit "$commit" --dirty "$dirty" --api-commit "$api_commit"

if [ -s "$work/run/api.err" ]; then
    echo "== the fake API logged problems (first lines):"
    head -5 "$work/run/api.err"
fi

echo
python3 -I "$here/perf.py" table "$out"

if [ "${RECORD:-0}" = 1 ]; then
    python3 -I "$here/perf.py" record "$out" "$here/RESULTS.md" --title "${TITLE:-}" --notes "${NOTES:-}"
fi
