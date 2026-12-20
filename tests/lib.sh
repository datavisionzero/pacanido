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

# run_db_fixture CONTAINER IMAGE WORK SCRIPT
# The live SQLite database and its WAL must be accessed from the same kernel.
# A host-side Python process cannot share SQLite locks with a Docker VM on macOS.
run_db_fixture() {
    docker run --rm --user "$(id -u):$(id -g)" --network "container:$1" \
        -v "$3/data:/data" -v "$3/media:/media" -v "$PWD/$4:/fixture.py:ro" \
        -e PACANIDO_TEST_PASSWORD -e PACANIDO_TEST_DATA=/data -e PACANIDO_TEST_MEDIA=/media \
        -e PACANIDO_BASE_URL=http://127.0.0.1:8080 --entrypoint python3 "$2" /fixture.py
}

# Use the container's loopback interface. The source disappears with the server.
start_sample_source() {
    docker exec -i "$1" sh -c 'cat > /tmp/sample.py' <tests/sample.py
    docker exec -d "$1" python3 /tmp/sample.py
    docker exec -i "$1" python3 - <<'PY'
import time
from urllib.request import urlopen
for attempt in range(50):
    try:
        with urlopen("http://127.0.0.1:19091/v1/capabilities", timeout=1) as response:
            break
    except OSError:
        time.sleep(.1)
else:
    raise RuntimeError("The test metadata source did not start")
PY
}
