# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License.
"""Exercise the packaged production image with disposable PostgreSQL and LocalStack KMS."""

from contextlib import contextmanager
import json
import os
import secrets
import sys
import time

from test_compose_manual_rc1_rollback import (
    assert_current_schema,
    assert_revision,
    assert_secret_isolation,
    transfer_database,
    wait_ready_with_diagnostics,
)
from test_compose_release_lifecycle import free_port, run
from compose_quickstart import ALL_SECRET_KEYS, parse_environment
from package_quickstart import package

KMS_CONFIGURATION = """\
services:
  kms:
    image: localstack/localstack:3.6.0
    environment:
      SERVICES: kms
    healthcheck:
      test: [CMD-SHELL, awslocal kms list-keys >/dev/null]
      interval: 2s
      timeout: 5s
      retries: 45
"""
CANDIDATE_OVERRIDE = """\
services:
  honua:
    restart: 'no'
    environment:
      AWS_ACCESS_KEY_ID: test
      AWS_SECRET_ACCESS_KEY: test
      AWS_REGION: us-east-1
      AWS_DEFAULT_REGION: us-east-1
      AWS_EC2_METADATA_DISABLED: 'true'
      AWS_ENDPOINT_URL_KMS: http://kms:4566
"""
KEY_RING_ARN = "Operations__SecretChannel__AwsKmsKeyArn"
CONNECTION_ARN = "Operations__SecretChannel__AwsKmsConnectionKeyArn"
RING_FINGERPRINT = "SELECT md5(string_agg(element, '' ORDER BY key_sequence)) FROM honua.data_protection_keys"
RECOVERY_MARKER = "public.managed_custody_recovery_marker"


def create_test_key(compose, env):
    return run(compose + ["exec", "-T", "kms", "awslocal", "kms", "create-key",
                          "--query", "KeyMetadata.Arn", "--output", "text"], env=env)


@contextmanager
def packaged_deployment(directory):
    candidate = os.environ["HONUA_LIFECYCLE_IMAGE"]
    executor = os.environ["HONUA_LIFECYCLE_EXECUTOR_IMAGE"]
    install = directory / "install"
    package(install, dict(server=candidate, executor=executor, worker=candidate), "2026.1-rc.2")
    kms = install / "kms.yaml"
    kms.write_text(KMS_CONFIGURATION)
    override = install / "candidate.yaml"
    override.write_text(CANDIDATE_OVERRIDE)
    port, grpc_port = free_port(), free_port()
    while port == grpc_port:
        grpc_port = free_port()
    project = "honua-managed-" + secrets.token_hex(4)
    common = ["docker", "compose", "--project-directory", str(install), "-p", project]
    kms_compose = common + ["-f", str(kms)]
    compose = common + ["-f", str(install / "compose.yaml"), "-f", str(kms), "-f", str(override)]
    env = {key: value for key, value in os.environ.items()
           if key not in ALL_SECRET_KEYS
           and not key.upper().startswith(("AWS_", "COMPOSE_", "HONUA_", "OPERATIONS__"))}
    cleanup = kms_compose
    try:
        run(kms_compose + ["up", "-d", "--wait", "--wait-timeout", "120", "kms"], env=env)
        ring_key, connection_key, wrong_key = [create_test_key(kms_compose, env) for _ in range(3)]
        assert len({ring_key, connection_key, wrong_key}) == 3
        settings = {
            "COMPOSE_PROJECT_NAME": project,
            "HONUA_HTTP_PORT": str(port),
            "HONUA_GRPC_PORT": str(grpc_port),
            "Operations__SecretChannel__KeyRingProvider": "AwsKms",
            KEY_RING_ARN: ring_key,
            CONNECTION_ARN: connection_key,
        }
        env_file = install / ".env"
        env_file.write_text("".join(f"{key}={value}\n" for key, value in settings.items()))
        run([sys.executable, str(install / "quickstart.py"), "--init-only"], env=env)
        env.update(parse_environment(env_file.read_text().splitlines()))
        cleanup = compose
        assert_secret_isolation(compose, env, install)
        yield compose, env, install, port, candidate, wrong_key
    finally:
        run(cleanup + ["down", "--volumes", "--remove-orphans"], env=env, check=False)


def wait_for_wrong_key_exit(compose, env):
    container = run(compose + ["ps", "-aq", "honua"], env=env)
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        state = json.loads(run(["docker", "inspect", "--format", "{{json .State}}", container]))
        if state["Status"] == "exited":
            assert state["ExitCode"] != 0
            logs = run(compose + ["logs", "--no-color", "honua"], env=env)
            assert "Managed-key startup validation could not verify the persisted key ring" in logs
            return
        time.sleep(1)
    raise AssertionError("the production candidate did not exit when its persisted key ring could not be unwrapped")


def test_packaged_production_candidate_recovers_backup_with_original_managed_keys(tmp_path):
    with packaged_deployment(tmp_path) as (compose, env, install, port, candidate, wrong_key):
        def sql(statement):
            return run(compose + ["exec", "-T", "postgres", "psql", "-U", "honua", "-d", "honua",
                                  "-tA", "-v", "ON_ERROR_STOP=1", "-c", statement], env=env)

        deployment = (compose, env, install)
        run(compose + ["up", "-d", "honua"], env=env)
        wait_ready_with_diagnostics(port, "fresh managed PostgreSQL installation", deployment)
        assert_revision(compose, env, candidate)
        assert_current_schema(sql)
        original_container = run(compose + ["ps", "-q", "honua"], env=env)
        ring = sql(RING_FINGERPRINT)
        assert len(ring) == 32
        sql(f"CREATE TABLE {RECOVERY_MARKER}(value text); INSERT INTO {RECOVERY_MARKER} VALUES ('backup')")

        run(compose + ["stop", "honua"], env=env)
        backup = transfer_database(compose, env)
        assert backup.startswith(b"PGDMP")
        sql(f"UPDATE {RECOVERY_MARKER} SET value='after-backup'")
        transfer_database(compose, env, backup)
        assert sql(f"SELECT value FROM {RECOVERY_MARKER}") == "backup"
        assert sql(RING_FINGERPRINT) == ring

        restart = compose + ["up", "-d", "--no-deps", "--force-recreate", "honua"]
        wrong_env = dict(env, **{KEY_RING_ARN: wrong_key})
        run(restart, env=wrong_env)
        wait_for_wrong_key_exit(compose, wrong_env)
        assert sql(RING_FINGERPRINT) == ring

        run(restart, env=env)
        wait_ready_with_diagnostics(port, "cold start from restored PostgreSQL", deployment)
        assert run(compose + ["ps", "-q", "honua"], env=env) != original_container
        assert_revision(compose, env, candidate)
        assert_current_schema(sql)
        assert sql(RING_FINGERPRINT) == ring
        assert sql(f"SELECT value FROM {RECOVERY_MARKER}") == "backup"
