import http.server
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
import unittest


class HealthProbeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.directory = tempfile.TemporaryDirectory()
        cls.binary = str(Path(cls.directory.name) / 'probe')
        source = Path(__file__).resolve().parents[2] / 'docker/runtime/health-probe.c'
        subprocess.run(['cc', '-Wall', '-Wextra', '-Werror', '-o', cls.binary, str(source)], check=True)

    @classmethod
    def tearDownClass(cls):
        cls.directory.cleanup()

    def probe_status(self, status, path):
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(status if self.path == path and self.headers.get("Host") == "127.0.0.1" else 404)
                self.end_headers()

            def log_message(self, *args):
                pass

        with http.server.HTTPServer(('127.0.0.1', 0), Handler) as server:
            thread = threading.Thread(target=server.serve_forever)
            thread.start()
            try:
                return subprocess.run([self.binary, *(['--ready'] if path == '/healthz/ready' else [])], env={**os.environ, 'HONUA_HEALTH_PORT': str(server.server_port)},
                                      capture_output=True, timeout=8).returncode
            finally:
                server.shutdown()
                thread.join()

    def test_ready_succeeds(self):
        self.assertEqual(self.probe_status(200, '/healthz/ready'), 0)

    def test_executor_socket_must_accept_connections(self):
        with tempfile.TemporaryDirectory() as directory:
            path = str(Path(directory) / 'executor.sock')
            with socket.socket(socket.AF_UNIX) as listener:
                listener.bind(path)
                self.assertNotEqual(subprocess.run([self.binary, '--unix', path],
                                                  timeout=8).returncode, 0)
                listener.listen()
                self.assertEqual(subprocess.run([self.binary, '--unix', path],
                                               timeout=8).returncode, 0)
            self.assertNotEqual(subprocess.run([self.binary, '--unix', path],
                                              timeout=8).returncode, 0)

    def test_live_succeeds(self):
        self.assertEqual(self.probe_status(200, '/healthz/live'), 0)

    def test_degraded_fails(self):
        self.assertNotEqual(self.probe_status(503, '/healthz/ready'), 0)

    def test_refused_connection_fails(self):
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', 0))
            port = listener.getsockname()[1]
        self.assertNotEqual(subprocess.run([self.binary], env={**os.environ, 'HONUA_HEALTH_PORT': str(port)},
                                          capture_output=True, timeout=8).returncode, 0)

    def test_malformed_status_fails(self):
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', 0))
            listener.listen()
            def reply():
                with listener.accept()[0] as connection:
                    connection.recv(1024)
                    connection.sendall(b'HTTP/1.1 200invalid\r\n\r\n')
            thread = threading.Thread(target=reply)
            thread.start()
            try:
                result = subprocess.run([self.binary],
                                        env={**os.environ, 'HONUA_HEALTH_PORT': str(listener.getsockname()[1])},
                                        capture_output=True, timeout=8)
                self.assertNotEqual(result.returncode, 0)
            finally:
                thread.join()

    def fragmented_response(self, parts, delay):
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', 0))
            listener.listen()
            def reply():
                with listener.accept()[0] as connection:
                    connection.recv(1024)
                    for part in parts:
                        time.sleep(delay)
                        connection.sendall(part)
            thread = threading.Thread(target=reply)
            thread.start()
            try:
                return subprocess.run([self.binary],
                    env={**os.environ, 'HONUA_HEALTH_PORT': str(listener.getsockname()[1])},
                    capture_output=True, timeout=8).returncode
            finally:
                thread.join()

    def test_fragmented_status_line_succeeds(self):
        self.assertEqual(self.fragmented_response([b'HTTP/1.1 ', b'200 OK\r', b'\n\r\n'], 0.05), 0)

    def test_server_that_never_replies_fails(self):
        release = threading.Event()
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', 0))
            listener.listen()
            listener.settimeout(5)
            def hold_connection():
                with listener.accept()[0] as connection:
                    connection.recv(1024)
                    release.wait(10)
            thread = threading.Thread(target=hold_connection)
            thread.start()
            started = time.monotonic()
            try:
                result = subprocess.run([self.binary],
                    env={**os.environ, 'HONUA_HEALTH_PORT': str(listener.getsockname()[1])},
                    capture_output=True, timeout=5)
                self.assertNotEqual(result.returncode, 0)
                self.assertLess(time.monotonic() - started, 5)
                self.assertFalse(release.is_set())
            finally:
                release.set()
                thread.join()

    def test_invalid_port_fails(self):
        self.assertNotEqual(subprocess.run([self.binary], env={**os.environ, 'HONUA_HEALTH_PORT': '65536'},
                                          capture_output=True, timeout=8).returncode, 0)

    def test_security_probe_reports_reason_when_constraints_fail(self):
        result = subprocess.run([self.binary, '--security'], capture_output=True, text=True, timeout=8)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, '')
        self.assertIn('security probe:', result.stderr)


if __name__ == '__main__':
    unittest.main()
