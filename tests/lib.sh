# Shared helpers for the test harnesses: . "$(dirname "$0")/lib.sh"

# wait_ready CONTAINER URL [CURL_OPTION...]: wait until URL answers with a success status. After
# PACANIDO_WAIT_SECONDS (default 90) fail with the container's log, so a server that never starts
# does not surface later as an unrelated client error.
wait_ready() {
    _wait_container=$1 _wait_url=$2
    shift 2
    _wait_left=${PACANIDO_WAIT_SECONDS:-90}
    until curl -fsS --max-time 5 -o /dev/null "$@" "$_wait_url" 2>/dev/null; do
        _wait_left=$((_wait_left - 1))
        if [ "$_wait_left" -le 0 ]; then
            echo "$_wait_url did not answer within ${PACANIDO_WAIT_SECONDS:-90} s. Log of container $_wait_container:" >&2
            docker logs "$_wait_container" >&2 2>&1 || true
            return 1
        fi
        sleep 1
    done
}
