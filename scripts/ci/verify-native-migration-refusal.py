#!/usr/bin/env python3
"""Bounded real native-image migration-refusal regression (honua-server#5722)."""
from __future__ import annotations

import argparse
import base64
import json
import re
import subprocess
import tempfile
import time
import uuid
from pathlib import Path
from typing import NamedTuple

REFUSAL = "Migration safety gate blocked pending contract-phase migration(s) on an existing database:"
CONTRACT = "038_DropV1MetadataGraphTables"
CONTAINER_LIMITS = ("--memory", "1g", "--memory-swap", "1g", "--cpus", "1", "--pids-limit", "256",
                    "--log-opt", "max-size=10m", "--log-opt", "max-file=1")
TOKEN_PATH = "/tmp/honua-refusal.jwt"
def _unsigned_localstack_token() -> str:
    """Build the unsigned synthetic web-identity token accepted by LocalStack on the test network."""
    def encode(part: dict[str, str]) -> str:
        raw = json.dumps(part, separators=(",", ":")).encode("ascii")
        return base64.urlsafe_b64encode(raw).decode("ascii").rstrip("=")

    return f"{encode({'alg': 'none'})}.{encode({'sub': 'honua-refusal', 'aud': 'sts.amazonaws.com'})}."


LOCALSTACK_TOKEN = _unsigned_localstack_token()
DUMP_LIMIT_BYTES = 64 * 1024 * 1024


# Journaling 002 without its table makes attachment binding throw before the 038 contract gate
# (honua-server#6554). Apply the same embedded DDL the managed refusal test applies.
_ATTACHMENT_DDL = (
    Path(__file__).resolve().parents[2] / "src/Honua.Server/Migrations/002_CreateAttachmentsTable.sql"
).read_text(encoding="utf-8")
# An older database is refused before the contract gate under test is reached.
UPGRADE_FLOOR = json.loads(
    (Path(__file__).resolve().parents[2] / "eng/schema/released-schemas.v1.json").read_text(encoding="utf-8")
)["upgradeFloor"]["migration"]
SEED = f"""CREATE EXTENSION IF NOT EXISTS postgis;
CREATE SCHEMA IF NOT EXISTS honua;
{_ATTACHMENT_DDL}
CREATE TABLE public.schema_versions (
 schemaversionsid serial PRIMARY KEY, scriptname varchar(255) NOT NULL,
 applied timestamp without time zone NOT NULL);
INSERT INTO public.schema_versions (scriptname, applied)
VALUES ('Honua.Server.Migrations.002_CreateAttachmentsTable.sql', NOW()), ('{UPGRADE_FLOOR}', NOW());
"""


def docker(*args: str, timeout: int = 60, input: str | None = None) -> str:
    return subprocess.run(["docker", *args], check=True, capture_output=True,
                          text=True, timeout=timeout, input=input).stdout.strip()


def kms_docker_args(container: str, network: str) -> list[str]:
    script = Path(__file__).resolve().with_name("start-test-kms.sh")
    result = subprocess.run(["bash", str(script), container, network, "--web-identity"], check=True,
                            stdout=subprocess.PIPE, text=True, timeout=240)
    entries = result.stdout.splitlines()
    if f"AWS_WEB_IDENTITY_TOKEN_FILE={TOKEN_PATH}" not in entries or has_ambient_aws_identity(entries):
        raise ValueError("native AWS test requires a projected token and no ambient credentials or region")
    return [arg for entry in entries for arg in ("--env", entry)]


def has_ambient_aws_identity(entries: list[str]) -> bool:
    keys = {"AWS_REGION", "AWS_DEFAULT_REGION", "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN",
            "AWS_PROFILE", "AWS_SHARED_CREDENTIALS_FILE", "AWS_CONFIG_FILE", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
            "AWS_CONTAINER_CREDENTIALS_FULL_URI"}
    return any(name in keys and value for name, _, value in (entry.partition("=") for entry in entries))


def projected_identity_observed(logs: str) -> bool:
    operations = ("sts.AssumeRoleWithWebIdentity", "kms.Encrypt", "kms.Decrypt")
    return all(re.search(rf"\bAWS {re.escape(operation)} => 200\b", logs) for operation in operations)


def validate(exit_code: int, logs: str, dumps: list[str], oom: bool) -> None:
    if exit_code != 1 or oom:
        raise ValueError(f"expected clean exit 1, observed exit={exit_code}, OOMKilled={oom}")
    if REFUSAL not in logs or CONTRACT not in logs:
        raise ValueError("missing positive migration safety refusal and pending 038 contract evidence")
    if any(text in logs for text in ("Now listening on:", "Unhandled exception", "server.unhandled_error")):
        raise ValueError("refused boot served requests or propagated an unhandled exception")
    if dumps:
        raise ValueError(f"crash dumps created: {dumps}")


def is_dump(path: str) -> bool:
    name = Path(path).name.lower()
    return name == "core" or name.startswith("core.") or name.endswith((".dmp", ".mdmp", ".core"))


class Resources(NamedTuple):
    network: str
    postgres: str
    kms: str
    server: str


def image_identity(image: dict) -> dict:
    return {"image_id": image["Id"], "repo_digests": image.get("RepoDigests", []),
            "image_source_sha": (image["Config"].get("Labels") or {}).get("org.opencontainers.image.revision")}


def verify_image(image: dict, source_sha: str) -> None:
    labels = image["Config"].get("Labels") or {}
    if labels.get("honua.runtime.compilation") != "native-aot":
        raise ValueError("image must declare native-aot compilation")
    if image["Config"].get("Entrypoint") != ["/app/Honua.Server"]:
        raise ValueError("expected production native entrypoint")
    if image_identity(image)["image_source_sha"] != source_sha:
        raise ValueError("image revision does not match requested source SHA")
    # Never inherit approval/skip settings, including from a caller's environment.
    env = image["Config"].get("Env") or []
    if has_ambient_aws_identity(env):
        raise ValueError("image bakes in AWS credentials or a region that masks projected identity behavior")
    forbidden = ("honua_skip_migrations", "honua_approve_contract_migrations", "database__migrationsafety__")
    if any(value.split("=", 1)[0].lower().startswith(forbidden) for value in env):
        raise ValueError("image bakes in migration skip, approval, or safety overrides")


def start_postgres(resources: Resources) -> None:
    docker("network", "create", "--internal", resources.network)
    docker("run", "-d", "--name", resources.postgres, "--network", resources.network, *CONTAINER_LIMITS,
           "-e", "POSTGRES_PASSWORD=refusal-test", "-e", "POSTGRES_DB=honua_refusal",
           "postgis/postgis:16-3.4")
    deadline = time.monotonic() + 120
    while True:
        try:
            docker("exec", resources.postgres, "pg_isready", "-h", "127.0.0.1", "-U", "postgres", "-d", "honua_refusal", timeout=10)
            break
        except subprocess.CalledProcessError:
            if time.monotonic() >= deadline:
                raise TimeoutError("PostGIS did not become ready")
            time.sleep(2)
    docker("exec", "-i", resources.postgres, "psql", "-v", "ON_ERROR_STOP=1", "-U", "postgres",
           "-d", "honua_refusal", input=SEED)


def run_native_server(resources: Resources, image_id: str, timeout: int) -> None:
    # Managed custody verifies both keys before checking the migration gate.
    kms_env = kms_docker_args(resources.kms, resources.network)
    docker("create", "--name", resources.server, "--network", resources.network, *CONTAINER_LIMITS,
           "--ulimit", f"core={DUMP_LIMIT_BYTES}", "--ulimit", f"fsize={DUMP_LIMIT_BYTES}",
           "-e", "ASPNETCORE_ENVIRONMENT=Production", "-e", "DOTNET_ENVIRONMENT=Production",
           "-e", f"ConnectionStrings__DefaultConnection=Host={resources.postgres};Database=honua_refusal;Username=postgres;Password=refusal-test",
           "-e", "DataSource__Provider=postgis", "-e", "HONUA_ADMIN_PASSWORD=GatedBoot-Refusal-1a",
           "-e", "DOTNET_DbgEnableMiniDump=1", "-e", "COMPlus_DbgEnableMiniDump=1",
           "-e", "DOTNET_DbgMiniDumpName=/tmp/gated-boot.dmp",
           "-e", "COMPlus_DbgMiniDumpName=/tmp/gated-boot.dmp",
           *kms_env, image_id)
    with tempfile.TemporaryDirectory() as tmp:
        token = Path(tmp) / "token"
        token.write_text(LOCALSTACK_TOKEN, encoding="ascii")
        token.chmod(0o644)  # The server image runs as a non-root user.
        docker("cp", str(token), f"{resources.server}:{TOKEN_PATH}")
    docker("start", resources.server)
    docker("wait", resources.server, timeout=timeout)


def collect_refusal_evidence(resources: Resources, output: Path) -> tuple[dict, str]:
    state = json.loads(docker("inspect", resources.server))[0]["State"]
    # docker logs splits stdout/stderr; retain both streams for positive evidence.
    result = subprocess.run(["docker", "logs", resources.server], capture_output=True, text=True, check=True, timeout=30)
    logs = result.stdout + result.stderr
    (output / "server.log").write_text(logs)
    changes = docker("diff", resources.server).splitlines()
    dumps = [line[2:] for line in changes if line[:1] in ("A", "C") and is_dump(line[2:])]
    result = subprocess.run(["docker", "logs", resources.kms], capture_output=True, text=True, check=True, timeout=30)
    return {"exit_code": state["ExitCode"], "oom_killed": state["OOMKilled"], "dumps": dumps,
            "refusal_observed": REFUSAL in logs, "pending_contract_observed": CONTRACT in logs,
            "container_changes": changes, "projected_identity_observed": projected_identity_observed(result.stdout + result.stderr)}, logs


def verify_refusal(receipt: dict, logs: str) -> None:
    if not receipt["projected_identity_observed"]:
        raise ValueError("missing successful STS projected-role exchange or KMS round-trip evidence")
    validate(receipt["exit_code"], logs, receipt["dumps"], receipt["oom_killed"])


def read_journal(resources: Resources) -> list[str]:
    journal = docker("exec", resources.postgres, "psql", "-At", "-U", "postgres", "-d", "honua_refusal",
                     "-c", "SELECT scriptname FROM public.schema_versions ORDER BY scriptname")
    return journal.splitlines()


def save_receipt_and_cleanup(resources: Resources, receipt: dict, output: Path) -> None:
    # Preserve logs even on timeout; forcibly remove only this invocation's resources.
    try:
        result = subprocess.run(["docker", "logs", resources.server], capture_output=True, text=True, timeout=30)
        if result.returncode == 0:
            (output / "server.log").write_text(result.stdout + result.stderr)
    finally:
        (output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
        cleanup_errors = []
        cleanup = (("rm", "-f", resources.server, resources.kms, resources.postgres), ("network", "rm", resources.network))
        for command in cleanup:
            try:
                subprocess.run(["docker", *command], capture_output=True, timeout=60, check=False)
            except (subprocess.TimeoutExpired, OSError) as error:
                cleanup_errors.append(f"{command}: {error}")
        if cleanup_errors:
            (output / "receipt.json").write_text(json.dumps({**receipt, "cleanup_errors": cleanup_errors}, indent=2) + "\n")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", required=True)
    parser.add_argument("--source-sha", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--timeout", type=int, default=240)
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-f]{40}", args.source_sha) or not 1 <= args.timeout <= 600:
        parser.error("source SHA must be full lowercase SHA; timeout must be 1..600 seconds")
    args.output.mkdir(parents=True, exist_ok=True)
    suffix = uuid.uuid4().hex[:12]
    resources = Resources(*(f"honua-refusal-{kind}-{suffix}" for kind in ("net", "pg", "kms", "server")))
    receipt: dict = {"schema": "honua.native-migration-refusal/v1", "source_sha": args.source_sha,
                     "requested_image": args.image, "passed": False,
                     "dump_file_limit_bytes": DUMP_LIMIT_BYTES,
                     "dump_scope": "container filesystem; host core collector not inspected; signal exit always fails",
                     "container_limits": list(CONTAINER_LIMITS),
                     "core_pattern": Path("/proc/sys/kernel/core_pattern").read_text().strip()}
    try:
        image = json.loads(docker("image", "inspect", args.image))[0]
        receipt.update(image_identity(image))
        verify_image(image, args.source_sha)
        start_postgres(resources)
        run_native_server(resources, image["Id"], args.timeout)
        evidence, logs = collect_refusal_evidence(resources, args.output)
        receipt.update(evidence)
        verify_refusal(receipt, logs)
        receipt["journal_after"] = read_journal(resources)
        if receipt["journal_after"] != ["Honua.Server.Migrations.002_CreateAttachmentsTable.sql", UPGRADE_FLOOR]:
            raise ValueError("refused boot changed the seeded migration journal")
        receipt["passed"] = True
        print(json.dumps(receipt, indent=2))
    except Exception as error:
        receipt["error"] = str(error)
        raise
    finally:
        save_receipt_and_cleanup(resources, receipt, args.output)


if __name__ == "__main__":
    main()
