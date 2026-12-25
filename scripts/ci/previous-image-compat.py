#!/usr/bin/env python3
"""Prove that the previous server image still works after this change's migrations (ADR-0093).

    previous-image-compat.py applies --base-ref HEAD^1
    previous-image-compat.py run --base-ref HEAD^1 --candidate-dll <Honua.Server.dll> --output <dir>

`run` migrates an empty PostGIS with the previous image, loads the seed of the commit that image was
built from, and migrates again with the candidate build. It then starts the previous image on that
database, and reads and writes a seeded layer through it. The previous image is the newest entry of
eng/schema/released-schemas.v1.json, or `nightly-aot` (the newest trunk commit whose full CI run
passed) while no upgradable release is published. A published release that the list lacks fails the run. Only a completed read, write and read-back exits 0; the verdict
and its evidence are in <dir>/receipt.json. Needs Docker, git and the .NET runtime.
"""

from __future__ import annotations

import argparse
import fnmatch
import json
import os
from pathlib import Path, PurePosixPath
import re
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

REPO_ROOT = Path(__file__).resolve().parents[2]
RECEIPT_SCHEMA = "honua.previous-image-compatibility/v1"
NIGHTLY_IMAGE = "ghcr.io/honua-io/honua-server:nightly-aot"
RELEASED_SCHEMAS = "eng/schema/released-schemas.v1.json"
PUBLISHED_RELEASES = "https://api.github.com/repos/honua-io/honua-release/releases?per_page=100"
RELEASE_NAME = re.compile(r"(\d+)\.(\d+)(?:\.(\d+))?(?:-rc\.(\d+))?")
def _default_postgis_image() -> str:
    fixture = REPO_ROOT / "tests/dotnet/Honua.TestKit.Postgres/PostgresFixture.cs"
    match = re.search(
        r'public\s+const\s+string\s+DefaultImage\s*=\s*"([^"]+)"\s*;',
        fixture.read_text(encoding="utf-8"),
    )
    if not match:
        raise RuntimeError(f"Could not find DefaultImage in {fixture}")
    return match.group(1)


POSTGIS_IMAGE = _default_postgis_image()
SEED_SQL = "tests/seed/base-schema.sql"
SEEDED_LAYER = "rest/services/test_service/FeatureServer/0"
ADMIN_KEY = "previous-image-compat-admin-1a"
COMPATIBLE = "compatible"
STARTUP_TIMEOUT_SECONDS = 240
JOURNAL_SQL = "SELECT scriptname FROM public.schema_versions ORDER BY schemaversionsid;"
APPLIES_TO = (
    "src/Honua.Server/Migrations/*.sql",
    "src/Honua.Db/Postgres/Migrations/*.sql",
    "src/Honua.Core/Core/Features/Infrastructure/Migrations/*",
    "src/Honua.Db/Postgres/Features/Infrastructure/Migrations/*",
    RELEASED_SCHEMAS,
    "scripts/ci/previous-image-compat*",
)


class Incompatible(Exception):
    """The gate cannot show that the previous image works."""


def applies(paths):
    return any(fnmatch.fnmatchcase(path, pattern) for path in paths for pattern in APPLIES_TO)


def migration_name(journal_entry):
    """`Honua.Server.Migrations.126_X.sql` -> `126_X.sql`."""
    return ".".join(journal_entry.split(".")[-2:])


def previous_reference(released):
    releases = released["releases"]
    if not releases:
        return {"source": "nightly", "image": NIGHTLY_IMAGE, "revision": None}
    newest = releases[-1]
    return {"source": newest["release"], "image": newest["serverImage"], "revision": newest["serverRevision"]}


def release_order(name):
    """Order release names, a release candidate before its final release; None for any other tag."""
    version = RELEASE_NAME.fullmatch(name)
    if version is None:
        return None
    year, feature, patch, candidate = version.groups()
    return int(year), int(feature), int(patch or 0), int(candidate) if candidate else float("inf")


def published_releases():
    headers = {"Accept": "application/vnd.github+json"}
    if os.environ.get("GHCR_TOKEN"):
        headers["Authorization"] = f"Bearer {os.environ['GHCR_TOKEN']}"
    with urllib.request.urlopen(urllib.request.Request(PUBLISHED_RELEASES, headers=headers), timeout=30) as reply:
        return [release["tag_name"] for release in json.load(reply) if not release["draft"]]


def require_every_upgradable_release_listed(released, published):
    floor = release_order(released["upgradeFloor"]["release"])
    listed = {release["release"] for release in released["releases"]}
    unlisted = sorted(name for name in published
                      if name not in listed and (order := release_order(name)) is not None and order >= floor)
    if unlisted:
        raise Incompatible(f"published but missing from {RELEASED_SCHEMAS}: {', '.join(unlisted)}")


def judge(evidence):
    """Return why the evidence falls short of a pass, or None when it is complete."""
    missing = sorted(set(evidence["added_migrations"]) - set(map(migration_name, evidence["journal"])))
    if missing:
        return "the candidate build did not apply " + ", ".join(missing)
    if not evidence["ready"]:
        return "the previous image did not become ready: " + evidence["startup"]
    if evidence["journal_after"] != evidence["journal"]:
        return "the previous image changed the migration journal"
    smoke = evidence["smoke"]
    if not smoke["count_before"]:
        return "the previous image could not read the seeded layer"
    if smoke["written"] is not True:
        return "the previous image could not write to the seeded layer"
    if smoke["count_after"] != smoke["count_before"] + 1 or smoke["read_back"] != 1:
        return "the previous image did not read back what it wrote"
    return None


def startup_failure(logs):
    refusal = re.search(r"schema_reader_incompatible: [^\"\n]{1,1500}", logs)
    return refusal[0] if refusal else "see previous-image.log"


def run(command, *, timeout=120, check=True, stdin=None, env=None, cwd=None):
    return subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          timeout=timeout, check=check, input=stdin, env=env, cwd=cwd)


def docker(*arguments, **options):
    return run(["docker", *arguments], **options).stdout.strip()


def git(*arguments):
    return run(["git", *arguments], cwd=REPO_ROOT, timeout=300).stdout.strip()


def file_at(revision, path):
    git("fetch", "--quiet", "--depth=1", "origin", revision)
    return run(["git", "show", f"{revision}:{path}"], cwd=REPO_ROOT).stdout


def changed_paths(base_ref, *filters):
    return git("diff", "--no-renames", "--name-only", *filters, base_ref, "HEAD").splitlines()


def added_migrations(base_ref):
    return [PurePosixPath(path).name for path in changed_paths(base_ref, "--diff-filter=A")
            if applies([path]) and path.endswith(".sql") and "/Migrations/" in path]


def pull_previous(previous):
    docker("pull", "--quiet", "--platform", "linux/amd64", previous["image"], timeout=900)
    image = json.loads(docker("image", "inspect", previous["image"]))[0]
    labelled = (image["Config"].get("Labels") or {}).get("org.opencontainers.image.revision", "")
    if not re.fullmatch(r"[0-9a-f]{40}", labelled):
        raise Incompatible(f"{previous['image']} does not name the commit it was built from")
    if previous["revision"] not in (None, labelled):
        raise Incompatible(f"{previous['image']} was built from {labelled}, not {previous['revision']}")
    digests = image.get("RepoDigests") or []
    pinned_image = previous["image"]
    if "@sha256:" not in pinned_image:
        name_part = pinned_image.rsplit("/", 1)[-1]
        repository = pinned_image.rsplit(":", 1)[0] if ":" in name_part else pinned_image
        matching = next((digest for digest in digests if re.fullmatch(re.escape(repository) + r"@sha256:[0-9a-f]{64}", digest)), None)
        if matching:
            pinned_image = matching
    return {**previous, "image": pinned_image, "revision": labelled, "digests": digests}


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def psql(container, sql, timeout=300):
    return docker("exec", "-i", container, "psql", "-v", "ON_ERROR_STOP=1", "-At", "-U", "honua", "-d", "honua",
                  stdin=sql, timeout=timeout)


def journal_of(container):
    return psql(container, JOURNAL_SQL).splitlines()


def start_postgis(name, network, port):
    docker("run", "-d", "--name", name, "--network", network, "-p", f"127.0.0.1:{port}:5432",
           "-e", "POSTGRES_USER=honua", "-e", "POSTGRES_PASSWORD=honua", "-e", "POSTGRES_DB=honua",
           "-e", "POSTGIS_GDAL_ENABLED_DRIVERS=ENABLE_ALL", POSTGIS_IMAGE, "-c", "max_connections=200", timeout=900)
    deadline = time.monotonic() + 180
    # The image's temporary init server listens only on its socket, so a TCP probe waits for the final one.
    while run(["docker", "exec", name, "pg_isready", "-h", "127.0.0.1", "-U", "honua"], check=False).returncode:
        if time.monotonic() > deadline:
            raise Incompatible("PostGIS did not start")
        time.sleep(1)
    for extension in ("postgis", "postgis_raster", "unaccent", "pgcrypto"):
        psql(name, f"CREATE EXTENSION IF NOT EXISTS {extension};")


def server_settings(connection):
    """Both versions run configured alike, so only the image and the schema differ."""
    return {
        "ASPNETCORE_URLS": "http://+:8080",
        "Kestrel__Endpoints__Http__Url": "http://+:8080",
        "ASPNETCORE_ENVIRONMENT": "Development",
        "DOTNET_ENVIRONMENT": "Development",
        "ConnectionStrings__DefaultConnection": f"{connection};Database=honua;Username=honua;Password=honua",
        "HONUA_ADMIN_PASSWORD": ADMIN_KEY,
        "Licensing__DevGrantEdition": "Pro",
        "Authentication__PortalToken__RequireHttps": "false",
        "Security__ConnectionEncryption__MasterKey": "test-master-key-that-is-at-least-32-characters-long-for-security",
        "Security__ConnectionEncryption__Salt": "dGVzdC1zYWx0LWZvci1lbmNyeXB0aW9uLXRlc3RpbmctcHVycG9zZXM=",
    }


def migrate_with_previous(database, network, image):
    environment = [argument for key, value in server_settings(f"Host={database}").items() for argument in ("-e", f"{key}={value}")]
    return run(["docker", "run", "--rm", "--network", network, "--memory", "2g",
                *environment, "-e", "HONUA_MIGRATE_ONLY=true", image], check=False, timeout=900)


def migrate_with_candidate(dll, port, output):
    inherited = {key: value for key, value in os.environ.items()
                 if not key.upper().startswith(("HONUA_", "DATABASE__", "CONNECTIONSTRINGS__"))}
    result = run(["dotnet", str(dll)], check=False, timeout=900, cwd=dll.parent, env={
        **inherited, **server_settings(f"Host=127.0.0.1;Port={port};GSS Encryption Mode=Disable"), "HONUA_MIGRATE_ONLY": "true"})
    (output / "candidate-migrate.log").write_text(result.stdout + result.stderr, encoding="utf-8")
    if result.returncode:
        raise Incompatible(f"the candidate migration run exited {result.returncode}; see candidate-migrate.log")


def start_previous(name, network, database, port, image):
    environment = [argument for key, value in server_settings(f"Host={database}").items() for argument in ("-e", f"{key}={value}")]
    docker("run", "-d", "--name", name, "--network", network, "-p", f"127.0.0.1:{port}:8080",
           "--memory", "2g", *environment, image)


def request(url, form=None):
    body = urllib.parse.urlencode(form).encode() if form else None
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data=body, headers={"X-API-Key": ADMIN_KEY}), timeout=30) as reply:
            return reply.status, reply.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode("utf-8", "replace")
    except OSError as error:
        return 0, str(error)


def wait_until_ready(name, base):
    deadline = time.monotonic() + STARTUP_TIMEOUT_SECONDS
    while time.monotonic() < deadline:
        if request(f"{base}/healthz/ready") == (200, "Ready"):
            return True
        if docker("inspect", "-f", "{{.State.Running}}", name) != "true":
            return False
        time.sleep(2)
    return False


def json_reply(url, form=None):
    status, body = request(url, form)
    try:
        reply = json.loads(body)
    except ValueError:
        return {}
    return reply if status == 200 and isinstance(reply, dict) else {}


def feature_count(base, where):
    query = urllib.parse.urlencode({"where": where, "returnCountOnly": "true", "f": "json"})
    return json_reply(f"{base}/{SEEDED_LAYER}/query?{query}").get("count")


def smoke(base):
    marker = f"previous-image-{uuid.uuid4().hex[:8]}"
    feature = {"geometry": {"x": -122.41, "y": 37.77, "spatialReference": {"wkid": 4326}},
               "attributes": {"name": marker, "description": "previous image write"}}
    before = feature_count(base, "1=1")
    results = json_reply(f"{base}/{SEEDED_LAYER}/applyEdits", {"f": "json", "adds": json.dumps([feature])}).get("addResults") or []
    return {"count_before": before, "written": len(results) == 1 and results[0].get("success") is True,
            "count_after": feature_count(base, "1=1"), "read_back": feature_count(base, f"name = '{marker}'")}


def gather_evidence(arguments, receipt):
    suffix = uuid.uuid4().hex[:10]
    network, database, server = (f"honua-compat-{role}-{suffix}" for role in ("net", "db", "previous"))
    database_port, server_port = free_port(), free_port()
    receipt["added_migrations"] = added_migrations(arguments.base_ref)
    released = json.loads((REPO_ROOT / RELEASED_SCHEMAS).read_text(encoding="utf-8"))
    require_every_upgradable_release_listed(released, published_releases())
    receipt["previous"] = pull_previous(previous_reference(released))
    try:
        docker("network", "create", network)
        start_postgis(database, network, database_port)
        previous_migration = migrate_with_previous(database, network, receipt["previous"]["image"])
        (arguments.output / "previous-migrate.log").write_text(
            previous_migration.stdout + previous_migration.stderr, encoding="utf-8"
        )
        if previous_migration.returncode:
            raise Incompatible(f"the previous image migration run exited {previous_migration.returncode}; see previous-migrate.log")
        psql(database, file_at(receipt["previous"]["revision"], SEED_SQL), timeout=600)
        migrate_with_candidate(arguments.candidate_dll.resolve(), database_port, arguments.output)
        receipt["journal"] = journal_of(database)
        start_previous(server, network, database, server_port, receipt["previous"]["image"])
        base = f"http://127.0.0.1:{server_port}"
        receipt["ready"] = wait_until_ready(server, base)
        receipt["smoke"] = smoke(base) if receipt["ready"] else None
        logs = run(["docker", "logs", server], check=False)
        (arguments.output / "previous-image.log").write_text(logs.stdout + logs.stderr, encoding="utf-8")
        receipt["startup"] = "ready" if receipt["ready"] else startup_failure(logs.stdout + logs.stderr)
        receipt["journal_after"] = journal_of(database)
    finally:
        run(["docker", "rm", "-f", "-v", server, database], check=False)
        run(["docker", "network", "rm", network], check=False)


def execute(arguments):
    arguments.output.mkdir(parents=True, exist_ok=True)
    receipt = {"schema": RECEIPT_SCHEMA, "candidate": git("rev-parse", "HEAD"), "outcome": "incomplete"}
    try:
        gather_evidence(arguments, receipt)
        shortfall = judge(receipt)
    except Incompatible as error:
        shortfall = str(error)
    except (subprocess.SubprocessError, OSError, LookupError, ValueError) as error:
        shortfall = f"the gate could not finish: {error} {(getattr(error, 'stderr', None) or '')[-800:]}".strip()
    previous = receipt.get("previous") or {}
    is_nightly_fallback = previous.get("source") == "nightly"
    receipt.update(
        outcome="incompatible" if shortfall else COMPATIBLE,
        explanation=shortfall or "read, write and read-back passed",
        baseline="nightly-fallback" if is_nightly_fallback else ("released" if previous.get("source") else "unresolved"),
    )
    (arguments.output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    warning = (
        f"WARNING: {RELEASED_SCHEMAS} lists no released image; checked against nightly-aot fallback, not a published release.\n"
        if is_nightly_fallback else ""
    )
    print(f"{warning}{receipt['outcome']}: {receipt['explanation']}\n"
          f"Previous image: {previous.get('image', 'unresolved')} ({previous.get('source')}, commit {previous.get('revision')})\n"
          f"Migrations added by this change: {', '.join(receipt.get('added_migrations') or []) or 'none'}")
    return int(receipt["outcome"] != COMPATIBLE)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("applies", "run"):
        commands.add_parser(name).add_argument("--base-ref", required=True)
    commands.choices["run"].add_argument("--candidate-dll", type=Path, required=True)
    commands.choices["run"].add_argument("--output", type=Path, required=True)
    arguments = parser.parse_args()
    if arguments.command == "applies":
        print(str(applies(changed_paths(arguments.base_ref))).lower())
        return 0
    return execute(arguments)


if __name__ == "__main__":
    sys.exit(main())
