"""Exercise the canary script's probes and failure rollback behavior."""
import os
from pathlib import Path
import socketserver
import subprocess
import threading

import pytest

ROOT = Path(__file__).resolve().parents[3]


def _load_canary_script() -> str:
    return (ROOT / "scripts/cloud/deploy-canary.sh").read_text().split("# Main deployment logic", 1)[0]


@pytest.mark.parametrize("health_exit,expected_rc", [(0, 0), (1, 1)])
def test_canary_probes_without_bash_and_fails_on_unhealthy(tmp_path, health_exit, expected_rc):
    invocations = []
    script = _load_canary_script()
    harness = f'''
kubectl() {{
    echo "$*" >> "$TEST_LOG"
    if [[ "$1" == exec ]]; then
        while [[ "$1" != -- ]]; do shift; done
        shift
        [[ "$1" == /app/honua-healthcheck && "$2" == --ready ]] || return 127
        return {health_exit}
    fi
    return 126
}}
date() {{
    local count=0
    [[ ! -f "$TEST_CLOCK" ]] || read -r count < "$TEST_CLOCK"
    echo $((count + 1)) > "$TEST_CLOCK"
    if ((count < 2)); then echo 0; else echo 2; fi
}}
sleep() {{ :; }}
monitor_canary_metrics
'''
    log_path = tmp_path / "kubectl.log"
    result = subprocess.run(
        ["bash", "-c", script + harness, "probe-test", "test-image"],
        env=os.environ | {
            "TEST_CLOCK": str(tmp_path / "clock"),
            "TEST_LOG": str(log_path),
            "PROMOTION_DELAY": "1",
        },
        capture_output=True, text=True, timeout=10,
    )
    assert result.returncode == expected_rc, result.stdout + result.stderr
    invocations = log_path.read_text().splitlines()
    assert invocations
    assert all("bash -c" not in line for line in invocations)
    assert any("/app/honua-healthcheck --ready" in line for line in invocations)


@pytest.mark.parametrize("status,expected_rc", [("200 OK", 0), ("503 Unavailable", 1)])
def test_canary_probes_v1_metrics_health_when_admin_key_set(tmp_path, status, expected_rc):
    requests = []

    class Handler(socketserver.BaseRequestHandler):
        def handle(self):
            data = b""
            while b"\r\n\r\n" not in data:
                chunk = self.request.recv(4096)
                if not chunk:
                    break
                data += chunk
            requests.append(data)
            self.request.sendall(f"HTTP/1.0 {status}\r\nContent-Length: 0\r\n\r\n".encode())

    with socketserver.TCPServer(("127.0.0.1", 0), Handler) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        script = _load_canary_script()
        harness = '''
kubectl() {
    if [[ "$1" == exec ]]; then
        while [[ "$1" != -- ]]; do shift; done
        shift
        [[ "$1" == /app/honua-healthcheck && "$2" == --ready ]] || return 127
        return 0
    fi
    if [[ "$1" == port-forward ]]; then
        sleep 10
        return 0
    fi
    return 126
}
date() {
    local count=0
    [[ ! -f "$TEST_CLOCK" ]] || read -r count < "$TEST_CLOCK"
    echo $((count + 1)) > "$TEST_CLOCK"
    if ((count < 2)); then echo 0; else echo 2; fi
}
sleep() { :; }
monitor_canary_metrics
'''
        result = subprocess.run(
            ["bash", "-c", script + harness, "probe-test", "test-image"],
            env=os.environ | {
                "TEST_CLOCK": str(tmp_path / "clock"),
                "PROMOTION_DELAY": "1",
                "ADMIN_API_KEY": "test-admin-key",
                "CANARY_PROBE_LOCAL_PORT": str(server.server_address[1]),
            },
            capture_output=True, text=True, timeout=10,
        )
        server.shutdown()
        worker.join()

    assert result.returncode == expected_rc, result.stdout + result.stderr
    assert requests, "expected /api/v1/metrics/health probe request"
    assert all(req.startswith(b"GET /api/v1/metrics/health HTTP/1.") for req in requests)
    assert all(b"X-API-Key: test-admin-key" in req or b"x-api-key: test-admin-key" in req for req in requests)


def test_canary_retries_after_curl_connection_failure(tmp_path):
    script = _load_canary_script()
    attempts_file = tmp_path / "attempts"
    harness = '''
kubectl() {
    if [[ "$1" == exec ]]; then return 0; fi
    if [[ "$1" == port-forward ]]; then sleep 10; return 0; fi
    return 126
}
curl() {
    local count=0
    [[ ! -f "$TEST_ATTEMPTS" ]] || read -r count < "$TEST_ATTEMPTS"
    count=$((count + 1))
    echo "$count" > "$TEST_ATTEMPTS"
    if ((count == 1)); then
        printf "000"
        return 7
    fi
    printf "200"
    return 0
}
date() {
    local count=0
    [[ ! -f "$TEST_CLOCK" ]] || read -r count < "$TEST_CLOCK"
    echo $((count + 1)) > "$TEST_CLOCK"
    if ((count < 2)); then echo 0; else echo 2; fi
}
sleep() { :; }
monitor_canary_metrics
'''
    result = subprocess.run(
        ["bash", "-c", script + harness, "probe-test", "test-image"],
        env=os.environ | {
            "TEST_CLOCK": str(tmp_path / "clock"),
            "TEST_ATTEMPTS": str(attempts_file),
            "PROMOTION_DELAY": "1",
            "ADMIN_API_KEY": "test-admin-key",
            "CANARY_PROBE_LOCAL_PORT": "19999",
        },
        capture_output=True, text=True, timeout=10,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert int(attempts_file.read_text().strip()) >= 3
