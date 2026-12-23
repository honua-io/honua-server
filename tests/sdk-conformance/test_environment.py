# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the environment script that need no container."""

from __future__ import annotations

import json
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

import environment  # noqa: E402
from environment import (  # noqa: E402
    Addresses, ConformanceEnvironment, StartError, candidate_reference, locked_images, server_image)

DIGEST = "sha256:" + "a" * 64
VERIFY_ACTION = SUITE_DIR.parents[1] / ".github/actions/sdk-conformance/verify/action.yml"
INTERRUPTED_START = """
import sys, time
import environment

def start(self, *_):
    self.resources["containers"].append("started")
    self.remember()
    print("started", flush=True)
    time.sleep(30)

environment.ConformanceEnvironment.start = start
environment.subprocess.run = lambda command, **_: print(*command, flush=True)
sys.exit(environment.main())
"""


class EnvironmentTests(unittest.TestCase):
    def test_a_candidate_is_a_digest(self):
        self.assertEqual(candidate_reference(DIGEST), f"ghcr.io/honua-io/honua-server@{DIGEST}")
        self.assertEqual(candidate_reference(f"registry.test:5000/server@{DIGEST}"), f"registry.test:5000/server@{DIGEST}")
        for candidate in ("ghcr.io/honua-io/honua-server:latest", DIGEST[:-1], DIGEST + "\n", f"--privileged@{DIGEST}"):
            with self.subTest(candidate=candidate), self.assertRaises(StartError):
                candidate_reference(candidate)

    def test_the_tier_candidate_never_falls_back_to_the_locked_image(self):
        with self.assertRaisesRegex(StartError, "needs the digest of a candidate"):
            server_image("candidate", "")
        for tier in ("pr", "nightly", "candidate"):
            self.assertEqual(server_image(tier, DIGEST), candidate_reference(DIGEST))
        self.assertEqual([server_image(tier, "") for tier in ("pr", "nightly")], [locked_images()["serverImage"]] * 2)

    def test_the_lock_names_both_images_and_the_origin_of_the_server_image(self):
        self.assertEqual(set(locked_images()), {"serverImage", "serverBuildDate", "serverSourceCommit", "databaseImage"})

    def test_a_lock_that_names_a_tag_is_refused(self):
        pinned = f"registry.test/server@{DIGEST}"
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "lock.json"
            lock.write_text(json.dumps({"serverImage": pinned, "databaseImage": pinned}), encoding="utf-8")
            self.assertEqual(locked_images(lock)["databaseImage"], pinned)
            for name in ("serverImage", "databaseImage"):
                for image in ("registry.test/server:latest", DIGEST, ""):
                    lock.write_text(json.dumps({"serverImage": pinned, "databaseImage": pinned, name: image}), encoding="utf-8")
                    with self.subTest(name=name, image=image), self.assertRaisesRegex(StartError, name):
                        locked_images(lock)

    def test_no_two_listeners_share_a_port(self):
        with mock.patch.object(environment, "resolve_port", side_effect=[7001, 7001, 7002, 7002, 7001, 7003]):
            addresses = Addresses(7001)
            addresses.pick("database")
            addresses.pick("proxy", "server")
        self.assertEqual(addresses.ports, {"server": 7001, "database": 7002, "proxy": 7003})

    def test_the_helpers_get_their_ports_right_before_they_start(self):
        steps = []
        with tempfile.TemporaryDirectory() as directory, mock.patch.multiple(
                environment, resolve_port=lambda port: steps.append("port") or port or 7000 + len(steps),
                run=lambda *command, **_: steps.append(command[1]) or ""), mock.patch.multiple(
                ConformanceEnvironment, install_seed_dependencies=lambda _: Path("python"),
                start_database=lambda *_: steps.append("database") or "database",
                start_helper=lambda _, script, *__: steps.append(script), start_server=lambda *_: steps.append("server")):
            ConformanceEnvironment(Path(directory)).start_containers(f"registry.test/server@{DIGEST}", Addresses(0))
        relevant = [step for step in steps if step != "pull"]
        self.assertEqual(relevant, ["port", "database", *["port"] * 6, "second_origin.py", "proxy.py", "server"])

    def test_an_interrupted_start_stops_what_it_started(self):
        for interruption in (signal.SIGINT, signal.SIGTERM):
            with self.subTest(interruption), tempfile.TemporaryDirectory() as directory:
                process = subprocess.Popen(
                    [sys.executable, "-c", INTERRUPTED_START, "start", "--state-dir", directory],
                    cwd=SUITE_DIR, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
                self.assertEqual(process.stdout.readline(), "started\n")
                process.send_signal(interruption)
                output, _ = process.communicate(timeout=10)
                self.assertEqual(output, "docker rm --force --volumes started\n")
                self.assertNotEqual(process.returncode, 0)
                self.assertFalse((Path(directory) / "resources.json").exists())

    def test_the_verify_action_always_ends_by_stopping_the_environment(self):
        last_step = VERIFY_ACTION.read_text(encoding="utf-8").split("\n    - name: ")[-1]
        self.assertIn("if: ${{ always() }}", last_step)
        self.assertIn('environment.py" stop --state-dir "$RUNNER_TEMP/sdk-conformance"', last_step)


if __name__ == "__main__":
    unittest.main()
