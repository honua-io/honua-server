# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
import json
import shutil
import tempfile
import unittest
from pathlib import Path

import sdk_contract as contract


class ContractTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def test_pin_and_cases(self):
        contract.verify_fixture(contract.FIXTURES)
        contract.validate_cases(contract.FIXTURES / "behavior.v1.json")

    def test_invalid_expectations(self):
        original = (contract.FIXTURES / "behavior.v1.json").read_text()
        path = self.root / "invalid.json"
        for section, key, value in [
            ("paging", "cases", []), ("paging", "serverCap", 6),
            ("identity", "services", ["same", "same"]), ("identity", "storageId", 0),
            ("extent", "ymax", 0), ("odata", "largeId", "1"),
            ("edit", "committedIds", [1, 3]), ("edit", "automaticReplayIds", [3]),
        ]:
            with self.subTest(section=section, key=key):
                case = json.loads(original)
                case[section][key] = value
                path.write_text(json.dumps(case))
                with self.assertRaises(ValueError):
                    contract.validate_cases(path)

    def test_drift(self):
        for name in ("behavior.v1.json", "behavior.v1.sha256"):
            with self.subTest(name=name):
                shutil.copytree(contract.FIXTURES, self.root, dirs_exist_ok=True)
                (self.root / name).write_text("changed")
                with self.assertRaises(ValueError):
                    contract.verify_fixture(self.root)

    def test_js_package_boundary(self):
        config = self.root / "config"
        config.mkdir()
        shutil.copy(contract.SERVER / "scripts/ci/retired-terms.v1.json", config)
        coverage = {}
        for role in ("sdk", "ui"):
            package = self.root / "packages" / role
            package.mkdir(parents=True)
            name = f"@honua/{role}"
            (package / "package.json").write_text(json.dumps(dict(name=name, version="1.0.0")))
            coverage[role] = dict(package=name, version="1.0.0")
        (config / "sdk-coverage.v1.json").write_text(json.dumps(coverage))
        path = config / "protocol-certification.v1.json"
        path.write_text(json.dumps(dict(canonicalClient="@honua/sdk", clientVersion="1.0.0")))
        contract.verify_js(self.root)
        path.write_text(json.dumps(dict(canonicalClient="@honua/sdk-js", clientVersion="1.0.0")))
        with self.assertRaisesRegex(ValueError, "protocol client"):
            contract.verify_js(self.root)

    def test_bad_claims(self):
        claim = dict(key="one", status="partial", entrypoints=["read"])
        for rows in ([], [claim, claim], [dict(claim, status="certified")],
                     [dict(claim, key="two")], [dict(claim, entrypoints=[])]):
            path = self.root / "claims.json"
            path.write_text(json.dumps(dict(coverage=rows)))
            with self.assertRaises(ValueError):
                contract.load_inventory(path, "coverage", {"one"})

    def test_missing_and_different(self):
        inventories = {"a": {"key": {"status": "partial"}}, "b": {}}
        row = contract.compare("key", inventories)
        self.assertFalse(row["disagreement"])
        self.assertEqual("unlisted", row["claims"]["b"]["status"])
        inventories["c"] = {"key": {"status": "covered"}}
        self.assertTrue(contract.compare("key", inventories)["disagreement"])


if __name__ == "__main__":
    unittest.main()
