#!/usr/bin/env bash
# The liquid host's GPU checks in parallel: one process per check. On WARP (Direct3D 12 in software) one check uses a few
# cores; the eight default checks one after another took about an hour, side by side they take as long as the slowest.
#   native/rust/checks.sh                    the default checks, the newest built test program
#   native/rust/checks.sh incline ooze       those checks
#   LIQUID_EXE=path native/rust/checks.sh    another build
#   native/rust/checks.sh incline:newtonian incline:semen20 incline:semen40
#                                            one check's cases each in a process of its own (check:case sets
#                                            LIQUID_<CHECK>=case, as LIQUID_INCLINE picks the incline's cases)
# Build first (cargo test --release --offline --no-run in native/rust). Each check runs from obj/check (a copy of the
# program), its output in obj/check/run_<check>.txt; LIQUID_ADAPTER and the other LIQUID_* settings pass through. Exit code:
# 0 when every check passed.
set -u
root=$(cd "$(dirname "$0")/../.." && pwd)
exe=${LIQUID_EXE:-$(ls -t "$root"/obj/rust/release/deps/gpu-*.exe | head -1)}
checks=${*:-floor film seam nozzle pressed soak sweep surface}
mkdir -p "$root/obj/check"
cp "$exe" "$root/obj/check/checks.exe"
cd "$root/obj/check" || exit 2
started=$(date +%s)
for spec in $checks; do
    c=${spec%%:*}
    out=${spec/:/_}
    (
        if [ "$spec" != "$c" ]; then
            export "LIQUID_$(echo "$c" | tr '[:lower:]' '[:upper:]')=${spec#*:}"
        fi
        LIQUID_ONLY=$c timeout "${LIQUID_TIMEOUT:-5400}" ./checks.exe > "run_$out.txt" 2>&1
        echo $? > "run_$out.exit"
    ) &
done
wait
failed=0
for spec in $checks; do
    out=${spec/:/_}
    code=$(cat "run_$out.exit" 2>/dev/null || echo "?")
    if [ "$code" = 0 ] && grep -q "gpu checks passed" "run_$out.txt"; then
        echo "$spec: passed"
    else
        echo "$spec: FAILED (exit $code): $(grep -m1 -A1 panicked "run_$out.txt" | tr '\n' ' ')"
        failed=1
    fi
done
echo "all in $(( $(date +%s) - started )) s"
exit $failed
