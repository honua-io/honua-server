#!/usr/bin/env python3
"""The journey's development Vault satisfies the packaged initializer and the documented Vault Transit setup."""
import base64
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest
from unittest.mock import patch

import compose_quickstart
import quickstart_dev_vault as vault


def decode(segment: str) -> bytes:
    return base64.urlsafe_b64decode(segment + "=" * (-len(segment) % 4))


class DevVaultTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.directory = Path(temporary.name)
        vault.prepare(self.directory)

    def test_prepared_settings_pass_the_packaged_managed_key_validation(self):
        values = compose_quickstart.parse_environment((self.directory / ".env").read_text().splitlines())
        with patch.dict(compose_quickstart.os.environ, {}, clear=True):
            settings, roots = compose_quickstart.managed_key_settings(self.directory, values)
        self.assertEqual("VaultTransit", roots["KeyRingProvider"])
        self.assertEqual(str(self.directory / "identity"), settings["HONUA_IDENTITY_DIRECTORY"])

    def test_overlay_follows_the_packaged_files_and_every_key_ring_service_trusts_the_vault(self):
        values = compose_quickstart.parse_environment((self.directory / ".env").read_text().splitlines())
        self.assertEqual(vault.PACKAGED_COMPOSE_FILES + ":" + vault.OVERLAY, values["COMPOSE_FILE"])
        services = json.loads((self.directory / vault.OVERLAY).read_text())["services"]
        for name in vault.KEY_RING_SERVICES:
            self.assertEqual("/run/honua/vault-tls/vault-ca.pem", services[name]["environment"]["SSL_CERT_FILE"])
            self.assertEqual({"vault-init": {"condition": "service_completed_successfully"}},
                             services[name]["depends_on"])
        self.assertRegex(services["vault"]["image"], r"@sha256:[a-f0-9]{64}\Z")
        self.assertIn("healthcheck", services["vault"])

    def test_overlay_and_provisioning_carry_nothing_compose_would_interpolate(self):
        self.assertNotIn("$", (self.directory / vault.OVERLAY).read_text())

    def test_workload_token_is_signed_for_the_role_and_outlives_the_journey(self):
        token = (self.directory / "identity/token").read_text()
        header, claims, signature = token.split(".")
        payload = json.loads(decode(claims))
        self.assertEqual({"alg": "RS256", "typ": "JWT"}, json.loads(decode(header)))
        self.assertEqual((vault.SUBJECT, vault.AUDIENCE), (payload["sub"], payload["aud"]))
        self.assertGreater(payload["exp"], time.time() + 60 * 60)
        with tempfile.NamedTemporaryFile() as signed:
            signed.write(decode(signature))
            signed.flush()
            verified = subprocess.run(
                ["openssl", "dgst", "-sha256", "-verify", str(self.directory / "vault-config/jwt.pub"),
                 "-signature", signed.name], input=f"{header}.{claims}".encode(), capture_output=True)
        self.assertEqual(0, verified.returncode)

    def test_policy_grants_only_transit_encrypt_and_decrypt_on_both_keys(self):
        paths = re.findall(r'path "([^"]+)"', vault.PROVISION)
        self.assertEqual({f"transit/{operation}/{key}" for operation in ("encrypt", "decrypt")
                          for key in (vault.RING_KEY, vault.CONNECTION_KEY)}, set(paths))

    def test_an_installed_directory_is_never_prepared_again(self):
        with self.assertRaises(ValueError):
            vault.prepare(self.directory)


if __name__ == "__main__":
    unittest.main()
