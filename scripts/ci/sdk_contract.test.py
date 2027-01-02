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

    def write_js_declarations(self, sdk_version="1.0.0", ui_version="1.0.0"):
        config = self.root / "config"
        config.mkdir(exist_ok=True)
        shutil.copy(contract.SERVER / "scripts/ci/retired-terms.v1.json", config)
        coverage = {}
        for role, version in (("sdk", sdk_version), ("ui", ui_version)):
            package = self.root / "packages" / role
            package.mkdir(parents=True, exist_ok=True)
            name = f"@honua/{role}"
            (package / "package.json").write_text(json.dumps(dict(name=name, version=version)))
            coverage[role] = dict(package=name, version=version)
        (config / "sdk-coverage.v1.json").write_text(json.dumps(coverage))
        path = config / "protocol-certification.v1.json"
        path.write_text(json.dumps(dict(canonicalClient="@honua/sdk", clientVersion=sdk_version,
                                        sourceRepository="honua-io/honua-sdk-js")))
        return path

    def test_js_package_boundary(self):
        path = self.write_js_declarations("1.0.0-alpha.0+build", "1.0.0-alpha.0+build")
        contract.verify_js(self.root)
        original = json.loads(path.read_text())
        for change in [dict(canonicalClient="@honua/sdk-js"), dict(clientVersion="1.0.0"),
                       dict(sourceRepository="honua-io/honua-sdk-python")]:
            with self.subTest(change=change):
                path.write_text(json.dumps({**original, **change}))
                with self.assertRaisesRegex(ValueError, "protocol client"):
                    contract.verify_js(self.root)

    def test_js_requires_matching_sdk_and_ui_versions(self):
        self.write_js_declarations("1.0.0", "1.1.0")
        with self.assertRaisesRegex(ValueError, "version"):
            contract.verify_js(self.root)

    def test_js_requires_current_exact_version(self):
        for version in ("0.5.2", "^1.0.0", "1.0.0-rc.01", "1.00.0", None):
            with self.subTest(version=version):
                self.write_js_declarations(version, version)
                with self.assertRaisesRegex(ValueError, "version"):
                    contract.verify_js(self.root)

    def test_inventory_requires_known_header(self):
        path = self.root / "claims.json"
        claim = dict(key="one", status="partial", entrypoints=["read"])
        for sdk, header in [
            ("dotnet", dict(schemaVersion="1.0.0", sourceRepository="honua-io/honua-sdk-dotnet")),
            ("python", dict(schemaVersion="sdk-coverage.v1")),
            ("js", dict(schemaVersion=1, format="honua.sdk.sdk-coverage.v1")),
        ]:
            layout = contract.LAYOUTS[sdk]
            document = {**header, layout.collection: [claim]}
            path.write_text(json.dumps(document))
            self.assertEqual({"one": claim}, contract.load_inventory(path, layout, {"one"}))
            for key in header:
                path.write_text(json.dumps({**document, key: True}))
                with self.assertRaisesRegex(ValueError, key):
                    contract.load_inventory(path, layout, {"one"})

    def test_bad_claims(self):
        claim = dict(key="one", status="partial", entrypoints=["read"])
        for rows in ([], [claim, claim], [dict(claim, status="certified")],
                     [dict(claim, key="two")], [dict(claim, entrypoints=[])],
                     [dict(claim, entrypoints=["read", "read"])], [{}], [None]):
            path = self.root / "claims.json"
            path.write_text(json.dumps(dict(schemaVersion="sdk-coverage.v1", capabilities=rows)))
            with self.assertRaises(ValueError):
                contract.load_inventory(path, contract.LAYOUTS["python"], {"one"})

    def test_missing_and_different(self):
        inventories = {"a": {"key": {"status": "partial"}}, "b": {}}
        row = contract.compare("key", inventories)
        self.assertFalse(row["disagreement"])
        self.assertEqual("unlisted", row["claims"]["b"]["status"])
        inventories["c"] = {"key": {"status": "covered"}}
        self.assertTrue(contract.compare("key", inventories)["disagreement"])


if __name__ == "__main__":
    unittest.main()
