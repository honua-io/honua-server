"""Contract tests for the pinned Fraunhofer FROST-Client 0.46 SensorThings lane."""
from __future__ import annotations

import json
import xml.etree.ElementTree as ET
from pathlib import Path
import unittest

REPO_ROOT = Path(__file__).resolve().parents[3]
FROST_DIR = REPO_ROOT / "docker" / "client-compat" / "frost"


class FrostClientLaneTests(unittest.TestCase):
    def test_pom_pins_frost_client_0_46(self) -> None:
        pom = ET.parse(FROST_DIR / "pom.xml").getroot()
        ns = {"m": "http://maven.apache.org/POM/4.0.0"}
        version = pom.findtext("m:properties/m:frost.client.version", namespaces=ns)
        self.assertEqual(version, "0.46")
        deps = {
            (d.findtext("m:groupId", namespaces=ns), d.findtext("m:artifactId", namespaces=ns))
            for d in pom.findall("m:dependencies/m:dependency", namespaces=ns)
        }
        self.assertIn(("de.fraunhofer.iosb.ilt", "FROST-Client"), deps)

    def test_dockerfile_uses_digest_pinned_base_images(self) -> None:
        lines = [
            line.strip()
            for line in (FROST_DIR / "Dockerfile").read_text(encoding="utf-8").splitlines()
            if line.strip().startswith("FROM ")
        ]
        self.assertEqual(len(lines), 2)
        for line in lines:
            self.assertIn("@sha256:", line)

    def test_lane_is_registered_in_manifest_compose_and_expected_pairs(self) -> None:
        lanes = json.loads((REPO_ROOT / "docker/client-compat/lanes.json").read_text(encoding="utf-8"))["lanes"]
        self.assertIn("frost", lanes)
        self.assertEqual(lanes["frost"]["client_lane"], "java-frost")
        self.assertEqual(lanes["frost"]["skip_allowance"], 0)
        pairs = json.loads((REPO_ROOT / "tests/baselines/client-compat/expected-pairs.json").read_text(encoding="utf-8"))["expected_pairs"]
        self.assertIn({"client_lane": "java-frost", "protocol": "sensorthings", "nightly_only": True}, pairs)

    def test_runner_covers_pagination_and_temporal_reads(self) -> None:
        source = (FROST_DIR / "src/main/java/io/honua/compat/frost/FrostClientCompatRunner.java").read_text(encoding="utf-8")
        for marker in ("fullIterator()", "phenomenonTime ge", "phenomenonTime desc", ".top(", ".skip(", "FROST-Client=0.46"):
            self.assertIn(marker, source)


if __name__ == "__main__":
    unittest.main()
