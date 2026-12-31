#!/usr/bin/env bash
# The single-use namespace contains only loopback. No host qdisc is changed.
set -euo pipefail
framework="${1:?net10.0 or net11.0}"
commit="${2:?candidate SHA}"
output="${3:?new results directory}"
case "$framework" in net10.0|net11.0) ;; *) exit 2 ;; esac
dll="$PWD/test/SharpLink.QuicTests/bin/Release/$framework/SharpLink.QuicTests.dll"
test -f "$dll"
test "$(git rev-parse HEAD)" = "$commit"
mkdir "$output"
for condition in loopback netem; do
    sudo -n unshare --net -- /bin/bash -euc '
        ip link set lo up
        if [[ "$1" == netem ]]; then
            tc qdisc add dev lo root netem delay 10ms loss 0.5%
        fi
        # Drop privileges before executing the benchmark or any repository code.
        exec setpriv --reuid "$2" --regid "$3" --clear-groups --no-new-privs \
            /usr/bin/python3 -B eng/perf/v5/transports.py "$4" "$5" "$1" "$6/$1" --commit "$7"
    ' transport "$condition" "$(id -u)" "$(id -g)" "$(readlink -f "$(command -v dotnet)")" "$dll" "$output" "$commit"
done
