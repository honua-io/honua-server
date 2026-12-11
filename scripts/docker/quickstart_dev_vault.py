"""A disposable Vault Transit key service for the archived quickstart journey.

A fresh install needs two managed wrapping keys and a workload identity before its first start. The
journey supplies them the way the quickstart documents for Vault Transit: a customer Compose overlay
runs a development Vault over TLS, provisions both keys and a JWT role, and the install directory holds
the signed workload token. Nothing here outlives the installation's `docker compose down --volumes`.
"""
from __future__ import annotations

import base64
import json
from pathlib import Path
import secrets
import subprocess
import tempfile
import time

VAULT_IMAGE = ("hashicorp/vault:2.2.2"
               "@sha256:dfa48c2fa2b0099ccb47681ec5c4804bf5aec9d6879ecfee07ad4b92a5427ad6")
OVERLAY = "compose.dev-vault.yaml"
PACKAGED_COMPOSE_FILES = "compose.yaml:compose.executor.yaml:compose.executor.image.yaml"
RING_KEY = "honua-ring"
CONNECTION_KEY = "honua-connections"
ROLE = "honua-server"
AUDIENCE = "honua-quickstart"
SUBJECT = "honua-quickstart-workload"
TOKEN_LIFETIME_SECONDS = 4 * 60 * 60
KEY_RING_SERVICES = ("honua", "compose-manager")

PROVISION = f"""set -eu
vault secrets list -format=json | grep -q '"transit/"' || vault secrets enable transit
for key in {RING_KEY} {CONNECTION_KEY}; do
  vault read "transit/keys/$key" >/dev/null 2>&1 || vault write -f "transit/keys/$key" type=aes256-gcm96
done
vault policy write {ROLE} - <<'POLICY'
path "transit/encrypt/{RING_KEY}" {{ capabilities = ["update"] }}
path "transit/decrypt/{RING_KEY}" {{ capabilities = ["update"] }}
path "transit/encrypt/{CONNECTION_KEY}" {{ capabilities = ["update"] }}
path "transit/decrypt/{CONNECTION_KEY}" {{ capabilities = ["update"] }}
POLICY
vault auth list -format=json | grep -q '"jwt/"' || vault auth enable jwt
vault write auth/jwt/config jwt_validation_pubkeys=@/vault-config/jwt.pub
vault write auth/jwt/role/{ROLE} role_type=jwt user_claim=sub bound_subject={SUBJECT} \\
  bound_audiences={AUDIENCE} token_policies={ROLE} token_ttl=1h
chmod 0644 /vault/tls/vault-ca.pem
"""


def overlay(root_token: str) -> dict:
    """Compose overlay: the Vault service, its provisioning step and CA trust for the key ring services."""
    trust = {
        "environment": {"SSL_CERT_FILE": "/run/honua/vault-tls/vault-ca.pem"},
        "volumes": ["./vault-tls:/run/honua/vault-tls:ro"],
        "depends_on": {"vault-init": {"condition": "service_completed_successfully"}},
    }
    vault_client = {"VAULT_ADDR": "https://vault:8200", "VAULT_CACERT": "/vault/tls/vault-ca.pem",
                    "VAULT_TOKEN": root_token}
    return {"services": {
        "vault": {
            "image": VAULT_IMAGE,
            "command": ["server", "-dev", "-dev-tls", "-dev-tls-cert-dir=/vault/tls", "-dev-tls-san=vault"],
            "environment": {"SKIP_SETCAP": "true", "VAULT_DEV_ROOT_TOKEN_ID": root_token,
                            "VAULT_DEV_LISTEN_ADDRESS": "0.0.0.0:8200"},
            "volumes": ["./vault-tls:/vault/tls"],
            "healthcheck": {
                "test": ["CMD", "vault", "status", "-address=https://127.0.0.1:8200",
                         "-ca-cert=/vault/tls/vault-ca.pem"],
                "interval": "2s", "timeout": "5s", "retries": 60},
        },
        "vault-init": {
            "image": VAULT_IMAGE,
            "user": "0:0",
            "entrypoint": ["sh", "/vault-config/provision.sh"],
            "environment": vault_client,
            "volumes": ["./vault-tls:/vault/tls", "./vault-config:/vault-config:ro"],
            "depends_on": {"vault": {"condition": "service_healthy"}},
        },
        **{name: trust for name in KEY_RING_SERVICES},
    }}


def environment(directory: Path) -> dict[str, str]:
    """The documented Vault Transit `.env` settings, plus the overlay after the packaged files."""
    prefix = "Operations__SecretChannel__"
    return {
        "COMPOSE_FILE": PACKAGED_COMPOSE_FILES + ":" + OVERLAY,
        prefix + "KeyRingProvider": "VaultTransit",
        prefix + "VaultAddress": "https://vault:8200",
        prefix + "VaultTransitMount": "transit",
        prefix + "VaultTransitKey": RING_KEY,
        prefix + "VaultTransitConnectionKey": CONNECTION_KEY,
        prefix + "VaultAuthMount": "jwt",
        prefix + "VaultRole": ROLE,
        prefix + "VaultJwtFile": "/run/honua/identity/token",
        "HONUA_IDENTITY_DIRECTORY": str(directory / "identity"),
    }


def _base64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def signed_workload_token(private_key: Path, now: int) -> str:
    """An RS256 workload JWT signed with OpenSSL, the tool the initializer already requires."""
    header = _base64url(json.dumps({"alg": "RS256", "typ": "JWT"}).encode())
    claims = _base64url(json.dumps({"sub": SUBJECT, "aud": AUDIENCE, "iat": now, "nbf": now - 60,
                                    "exp": now + TOKEN_LIFETIME_SECONDS}).encode())
    signing_input = f"{header}.{claims}"
    signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(private_key)],
                               input=signing_input.encode(), capture_output=True, check=True).stdout
    return f"{signing_input}.{_base64url(signature)}"


def prepare(directory: Path) -> None:
    """Write the overlay, provisioning script, public key, workload token and `.env` into a fresh install."""
    if (directory / ".env").exists():
        raise ValueError("The development Vault is prepared only for a fresh installation")
    for name, mode in (("identity", 0o755), ("vault-config", 0o755), ("vault-tls", 0o777)):
        (directory / name).mkdir()
        (directory / name).chmod(mode)
    with tempfile.TemporaryDirectory() as keys:
        private_key = Path(keys) / "jwt.key"
        subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                        "-out", str(private_key)], capture_output=True, check=True)
        public_key = subprocess.run(["openssl", "pkey", "-in", str(private_key), "-pubout"],
                                    capture_output=True, check=True, text=True).stdout
        token = signed_workload_token(private_key, int(time.time()))
    (directory / "vault-config/jwt.pub").write_text(public_key)
    (directory / "vault-config/provision.sh").write_text(PROVISION)
    (directory / "identity/token").write_text(token)
    for path in ("vault-config/jwt.pub", "vault-config/provision.sh", "identity/token"):
        (directory / path).chmod(0o644)
    (directory / OVERLAY).write_text(json.dumps(overlay(secrets.token_hex(24)), indent=2) + "\n")
    (directory / OVERLAY).chmod(0o640)
    (directory / ".env").write_text("".join(f"{key}={value}\n" for key, value in environment(directory).items()))
